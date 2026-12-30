// P0 boot safety & Rewind-gap fixes for SIGNALIS:
// 1. PCManager::.ctor() writes saves under Application.persistentDataPath (Radical's sandbox) instead of
//    read-only Application.dataPath (the Steam install).
// 2. LogAnywhere::Log() is stubbed so it never writes output_log_*.txt into Application.dataPath.
// 3. Singleton<T>::Awake() and get_Instance() repaired (fixes Rewind __IsInst gaps that caused StackOverflow).
// 4. FileBasedPrefsSaveFileModel::SetValueForNewKey() repaired (fixes Rewind __objklass() == __klass() gaps).
// 5. TMPro.TMP_ListPool<T> and UnityEngine.UI.ListPool<T> repaired (fixes Get() returning null).
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class BootFixes
{
    const string Tag = "BOOTFIX";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        int n = 0;
        string asm = module.Assembly.Name.Name;

        if (asm == "Assembly-CSharp")
        {
            n += RedirectPcManagerSaves(module, changed, log, errors);
            n += PlatformStubs.StubMethod(
                module,
                "System.Void LogAnywhere::Log(System.String,System.String,UnityEngine.LogType)",
                Tag, changed, log, errors);
            n += RepairSingleton(module, changed, log, errors);
            n += RepairFileBasedPrefs(module, changed, log, errors);
            n += RepairFileBasedPrefsGetSaveFile(module, changed, log, errors);
            n += RepairPostVhsProCtor(module, changed, log, errors);
            n += RepairColorGradingModel(module, changed, log, errors);
            n += RepairHighlightChoiceSprite(module, changed, log, errors);
            n += RepairHighlightChoice(module, changed, log, errors);
            n += RepairOptionsMenu(module, changed, log, errors);
            n += RepairSaveSystemWorkerBase(module, changed, log, errors);
            n += RepairBootScreenIntro(module, changed, log, errors);
            n += RepairInputGlyphs(module, changed, log, errors);
            n += RepairLayoutSwitcherGetIcon(module, changed, log, errors);
            n += RepairPauseMenuShowControls(module, changed, log, errors);
            n += RepairPatternCtors(module, changed, log, errors);
            n += RepairPatternLock(module, changed, log, errors);
            n += RepairPuzzleReaders(module, changed, log, errors);
            n += RepairTimedTrail(module, changed, log, errors);
            n += RepairInteractionIcon(module, changed, errors);
            n += RepairTweenArguments(module, changed, errors);
            n += RepairMainMenuAndGameplayGaps(module, changed, log, errors);
        }
        else if (asm == "Assembly-CSharp-firstpass")
        {
            n += RepairListPool(module, "TMPro.TMP_ListPool`1", changed, log, errors);
            n += RepairTweenRunner(module, "TMPro.TweenRunner`1", "TMPro.ITweenValue", changed, log, errors);
            n += RepairSetPropertyUtility(module, "TMPro.SetPropertyUtility", changed, log, errors);
            n += RepairTmpXmlTagStackPush(module, changed, log, errors);
            n += RepairTmpGenerateTextMesh(module, changed, log, errors);
            n += RepairNoiseAndGrain(module, changed, log, errors);
            n += RepairAimIkAndVlbGaps(module, changed, log, errors);
        }
        else if (asm == "UnityEngine.UI")
        {
            n += RepairListPool(module, "UnityEngine.UI.ListPool`1", changed, log, errors);
            n += RepairTweenRunner(module, "UnityEngine.UI.CoroutineTween.TweenRunner`1", "UnityEngine.UI.CoroutineTween.ITweenValue", changed, log, errors);
            n += RepairSetPropertyUtility(module, "UnityEngine.UI.SetPropertyUtility", changed, log, errors);
            n += RepairUiGraphicAndClipping(module, changed, log, errors);
            n += RepairInputLifecycle(module, changed, log, errors);
        }
        else if (asm == "UnityEngine.CoreModule")
        {
            n += RepairCoreModuleGaps(module, changed, log, errors);
            n += RepairMeshChannelArray(module, changed, log, errors);
        }
        else if (asm == "Sirenix.Utilities")
        {
            n += RepairSirenixGlobalConfig(module, changed, log, errors);
        }
        else if (asm == "AstarPathfindingProject")
        {
            n += RepairPathfindingListPool(module, changed, log, errors);
            n += RepairPathReturnQueue(module, changed, log, errors);
        }
        else if (asm == "ch.sycoforge.Decal")
        {
            n += RepairDecalSetConstructor(module, changed, log, errors);
            n += RepairDecalRenderTargets(module, changed, log, errors);
            n += RepairDecalEnumHelper(module, changed, log, errors);
        }

        PlatformStubs.CheckStacks(changed, Tag, errors);
        return n;
    }

    static int RedirectPcManagerSaves(ModuleDefinition module, ISet<MethodDefinition> changed,
                                      List<string> log, List<string> errors)
    {
        TypeDefinition pc = module.GetType("PCManager");
        if (pc == null) { errors.Add(Tag + ": no type PCManager"); return 0; }
        MethodDefinition ctor = pc.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.HasBody);
        if (ctor == null) { errors.Add(Tag + ": no PCManager::.ctor()"); return 0; }

        int hits = 0;
        foreach (Instruction ins in ctor.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr == null || mr.FullName != "System.String UnityEngine.Application::get_dataPath()") continue;
            var persistent = new MethodReference("get_persistentDataPath", module.TypeSystem.String, mr.DeclaringType) { HasThis = false };
            ins.Operand = persistent;
            changed.Add(ctor);
            log.Add(Tag + " PCManager::.ctor: Application.dataPath -> Application.persistentDataPath");
            hits++;
        }
        if (hits != 1) errors.Add(Tag + ": expected 1 Application.get_dataPath in PCManager::.ctor, found " + hits);
        return hits;
    }

    static int RepairSingleton(ModuleDefinition module, ISet<MethodDefinition> changed,
                               List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Singleton`1");
        if (td == null) { errors.Add(Tag + ": no type Singleton`1"); return 0; }
        MethodDefinition awake = td.Methods.FirstOrDefault(m => m.Name == "Awake" && m.HasBody);
        MethodDefinition getInst = td.Methods.FirstOrDefault(m => m.Name == "get_Instance" && m.HasBody);
        FieldDefinition fInst = td.Fields.FirstOrDefault(f => f.Name == "m_Instance");
        FieldDefinition fShut = td.Fields.FirstOrDefault(f => f.Name == "m_ShuttingDown");
        if (awake == null || getInst == null || fInst == null || fShut == null)
        {
            errors.Add(Tag + ": Singleton`1 missing expected members");
            return 0;
        }

        // Reuse existing UnityEngine.CoreModule references from get_Instance
        MethodReference opEq = FindCall(getInst, "System.Boolean UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)");
        MethodReference getTypeFromHandle = FindCall(getInst, "System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)");
        MethodReference findObj = FindCall(getInst, "UnityEngine.Object UnityEngine.Object::FindObjectOfType(System.Type)");
        MethodReference goCtor = FindCall(getInst, "System.Void UnityEngine.GameObject::.ctor()");
        MethodReference addComp = FindCall(getInst, "!!0 UnityEngine.GameObject::AddComponent<T>()");
        MethodReference objToString = FindCall(getInst, "System.String System.Object::ToString()");
        MethodReference strConcat = FindCall(getInst, "System.String System.String::Concat(System.String,System.String)");
        MethodReference setName = FindCall(getInst, "System.Void UnityEngine.Object::set_name(System.String)");
        MethodReference ddol = FindCall(getInst, "System.Void UnityEngine.Object::DontDestroyOnLoad(System.Object)") ??
                               FindCall(getInst, "System.Void UnityEngine.Object::DontDestroyOnLoad(UnityEngine.Object)");
        if (opEq == null || getTypeFromHandle == null || findObj == null || goCtor == null ||
            addComp == null || objToString == null || strConcat == null || setName == null || ddol == null)
        {
            errors.Add(Tag + ": Singleton`1::get_Instance missing expected UnityEngine call references");
            return 0;
        }

        GenericParameter tp = td.GenericParameters[0];
        var selfInst = new GenericInstanceType(td);
        selfInst.GenericArguments.Add(tp);
        var instField = new FieldReference(fInst.Name, fInst.FieldType, selfInst);
        var shutField = new FieldReference(fShut.Name, fShut.FieldType, selfInst);

        // 1. Awake(): if (m_Instance == null) m_Instance = this as T;
        {
            awake.Body = new MethodBody(awake) { InitLocals = true };
            ILProcessor il = awake.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldsfld, instField);
            il.Emit(OpCodes.Box, tp);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, opEq);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, tp);
            il.Emit(OpCodes.Unbox_Any, tp);
            il.Emit(OpCodes.Stsfld, instField);
            il.Append(done);
            changed.Add(awake);
            log.Add(Tag + " repaired Singleton`1::Awake()");
        }

        // 2. get_Instance():
        //    if (m_ShuttingDown) return default(T);
        //    if (m_Instance == null) {
        //        m_Instance = FindObjectOfType(typeof(T)) as T;
        //        if (m_Instance == null) {
        //            var go = new GameObject();
        //            m_Instance = go.AddComponent<T>();
        //            go.name = typeof(T).ToString() + " (Singleton)";
        //            DontDestroyOnLoad(go);
        //        }
        //    }
        //    return m_Instance;
        {
            getInst.Body = new MethodBody(getInst) { InitLocals = true };
            var vGo = new VariableDefinition(goCtor.DeclaringType);
            var vDef = new VariableDefinition(tp);
            getInst.Body.Variables.Add(vGo);
            getInst.Body.Variables.Add(vDef);
            ILProcessor il = getInst.Body.GetILProcessor();

            Instruction notShuttingDown = il.Create(OpCodes.Ldsfld, instField);
            Instruction retInst = il.Create(OpCodes.Ldsfld, instField);

            il.Emit(OpCodes.Ldsfld, shutField);
            il.Emit(OpCodes.Brfalse, notShuttingDown);
            il.Emit(OpCodes.Ldloca, vDef);
            il.Emit(OpCodes.Initobj, tp);
            il.Emit(OpCodes.Ldloc, vDef);
            il.Emit(OpCodes.Ret);

            il.Append(notShuttingDown);
            il.Emit(OpCodes.Box, tp);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, opEq);
            il.Emit(OpCodes.Brfalse, retInst);

            il.Emit(OpCodes.Ldtoken, tp);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Call, findObj);
            il.Emit(OpCodes.Isinst, tp);
            il.Emit(OpCodes.Unbox_Any, tp);
            il.Emit(OpCodes.Stsfld, instField);

            il.Emit(OpCodes.Ldsfld, instField);
            il.Emit(OpCodes.Box, tp);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, opEq);
            il.Emit(OpCodes.Brfalse, retInst);

            il.Emit(OpCodes.Newobj, goCtor);
            il.Emit(OpCodes.Stloc, vGo);
            il.Emit(OpCodes.Ldloc, vGo);
            il.Emit(OpCodes.Callvirt, addComp);
            il.Emit(OpCodes.Stsfld, instField);
            il.Emit(OpCodes.Ldloc, vGo);
            il.Emit(OpCodes.Ldtoken, tp);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Callvirt, objToString);
            il.Emit(OpCodes.Ldstr, " (Singleton)");
            il.Emit(OpCodes.Call, strConcat);
            il.Emit(OpCodes.Callvirt, setName);
            il.Emit(OpCodes.Ldloc, vGo);
            il.Emit(OpCodes.Call, ddol);

            il.Append(retInst);
            il.Emit(OpCodes.Ret);
            changed.Add(getInst);
            log.Add(Tag + " repaired Singleton`1::get_Instance()");
        }
        return 2;
    }

    static int RepairFileBasedPrefs(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("FileBasedPrefsSaveFileModel");
        if (td == null) { errors.Add(Tag + ": no type FileBasedPrefsSaveFileModel"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "SetValueForNewKey" && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no FileBasedPrefsSaveFileModel::SetValueForNewKey"); return 0; }

        FieldDefinition fStr = td.Fields.FirstOrDefault(f => f.Name == "StringData");
        FieldDefinition fInt = td.Fields.FirstOrDefault(f => f.Name == "IntData");
        FieldDefinition fFlt = td.Fields.FirstOrDefault(f => f.Name == "FloatData");
        FieldDefinition fBool = td.Fields.FirstOrDefault(f => f.Name == "BoolData");
        TypeDefinition tStr = td.NestedTypes.FirstOrDefault(t => t.Name == "StringItem");
        TypeDefinition tInt = td.NestedTypes.FirstOrDefault(t => t.Name == "IntItem");
        TypeDefinition tFlt = td.NestedTypes.FirstOrDefault(t => t.Name == "FloatItem");
        TypeDefinition tBool = td.NestedTypes.FirstOrDefault(t => t.Name == "BoolItem");
        if (fStr == null || fInt == null || fFlt == null || fBool == null ||
            tStr == null || tInt == null || tFlt == null || tBool == null)
        {
            errors.Add(Tag + ": FileBasedPrefsSaveFileModel missing expected fields or item types");
            return 0;
        }

        MethodDefinition cStr = tStr.Methods.First(x => x.IsConstructor && x.Parameters.Count == 2);
        MethodDefinition cInt = tInt.Methods.First(x => x.IsConstructor && x.Parameters.Count == 2);
        MethodDefinition cFlt = tFlt.Methods.First(x => x.IsConstructor && x.Parameters.Count == 2);
        MethodDefinition cBool = tBool.Methods.First(x => x.IsConstructor && x.Parameters.Count == 2);

        // Emit clean array-append logic without LINQ/List allocations:
        // if (value == null) return;
        // if (value is string) append StringItem; else if (value is int) ... else if (value is float) ... else if (value is bool) ...
        var arrayType = new TypeReference("System", "Array", module, module.TypeSystem.CoreLibrary);
        var arrayCopy = new MethodReference("Copy", module.TypeSystem.Void, arrayType) { HasThis = false };
        arrayCopy.Parameters.Add(new ParameterDefinition(arrayType));
        arrayCopy.Parameters.Add(new ParameterDefinition(arrayType));
        arrayCopy.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        m.Body = new MethodBody(m) { InitLocals = true };
        var vLen = new VariableDefinition(module.TypeSystem.Int32);
        var vStrArr = new VariableDefinition(fStr.FieldType);
        var vIntArr = new VariableDefinition(fInt.FieldType);
        var vFltArr = new VariableDefinition(fFlt.FieldType);
        var vBoolArr = new VariableDefinition(fBool.FieldType);
        m.Body.Variables.Add(vLen);
        m.Body.Variables.Add(vStrArr);
        m.Body.Variables.Add(vIntArr);
        m.Body.Variables.Add(vFltArr);
        m.Body.Variables.Add(vBoolArr);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction done = il.Create(OpCodes.Ret);

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brfalse, done);

        Action<TypeReference, FieldDefinition, TypeDefinition, MethodDefinition, VariableDefinition, bool, Instruction> emitBranch =
            (valType, field, itemType, itemCtor, vNewArr, isRef, nextLabel) =>
            {
                Instruction afterCopy = il.Create(OpCodes.Ldloc, vNewArr);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Isinst, valType);
                il.Emit(OpCodes.Brfalse, nextLabel);

                // len = (this.field != null) ? this.field.Length : 0
                Instruction hasArr = il.Create(OpCodes.Ldarg_0);
                Instruction afterLen = il.Create(OpCodes.Stloc, vLen);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Brtrue, hasArr);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Br, afterLen);
                il.Append(hasArr);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Append(afterLen);

                // newArr = new Item[len + 1]
                il.Emit(OpCodes.Ldloc, vLen);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Newarr, itemType);
                il.Emit(OpCodes.Stloc, vNewArr);

                // if (len > 0) Array.Copy(this.field, newArr, len)
                il.Emit(OpCodes.Ldloc, vLen);
                il.Emit(OpCodes.Brfalse, afterCopy);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ldloc, vNewArr);
                il.Emit(OpCodes.Ldloc, vLen);
                il.Emit(OpCodes.Call, arrayCopy);

                // newArr[len] = new Item(key, (T)value)
                il.Append(afterCopy);
                il.Emit(OpCodes.Ldloc, vLen);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                if (isRef) il.Emit(OpCodes.Castclass, valType);
                else il.Emit(OpCodes.Unbox_Any, valType);
                il.Emit(OpCodes.Newobj, itemCtor);
                il.Emit(OpCodes.Stelem_Ref);

                // this.field = newArr; return;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vNewArr);
                il.Emit(OpCodes.Stfld, field);
                il.Emit(OpCodes.Ret);
            };

        Instruction lInt = il.Create(OpCodes.Nop);
        Instruction lFlt = il.Create(OpCodes.Nop);
        Instruction lBool = il.Create(OpCodes.Nop);

        emitBranch(module.TypeSystem.String, fStr, tStr, cStr, vStrArr, true, lInt);
        il.Append(lInt);
        emitBranch(module.TypeSystem.Int32, fInt, tInt, cInt, vIntArr, false, lFlt);
        il.Append(lFlt);
        emitBranch(module.TypeSystem.Single, fFlt, tFlt, cFlt, vFltArr, false, lBool);
        il.Append(lBool);
        emitBranch(module.TypeSystem.Boolean, fBool, tBool, cBool, vBoolArr, false, done);
        il.Append(done);

        changed.Add(m);
        log.Add(Tag + " repaired FileBasedPrefsSaveFileModel::SetValueForNewKey");
        return 1;
    }

    static int RepairListPool(ModuleDefinition module, string typeName, ISet<MethodDefinition> changed,
                              List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType(typeName);
        if (td == null) { errors.Add(Tag + ": no type " + typeName); return 0; }
        MethodDefinition getM = td.Methods.FirstOrDefault(m => m.Name == "Get" && m.HasBody);
        MethodDefinition relM = td.Methods.FirstOrDefault(m => m.Name == "Release" && m.HasBody);
        MethodDefinition cctor = td.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
        if (getM == null || relM == null) { errors.Add(Tag + ": " + typeName + " missing Get/Release"); return 0; }

        var listInst = getM.ReturnType as GenericInstanceType;
        if (listInst == null) { errors.Add(Tag + ": " + typeName + "::Get does not return List<T>"); return 0; }
        var listCtor = new MethodReference(".ctor", module.TypeSystem.Void, listInst) { HasThis = true };
        var listClear = new MethodReference("Clear", module.TypeSystem.Void, listInst) { HasThis = true };

        // Get() => new List<T>();
        getM.Body = new MethodBody(getM) { InitLocals = true };
        {
            ILProcessor il = getM.Body.GetILProcessor();
            il.Emit(OpCodes.Newobj, listCtor);
            il.Emit(OpCodes.Ret);
        }
        changed.Add(getM);

        // Release(List<T> toRelease) => if (toRelease != null) toRelease.Clear();
        relM.Body = new MethodBody(relM) { InitLocals = true };
        {
            ILProcessor il = relM.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, listClear);
            il.Append(done);
        }
        changed.Add(relM);

        if (cctor != null)
        {
            cctor.Body = new MethodBody(cctor) { InitLocals = true };
            cctor.Body.GetILProcessor().Emit(OpCodes.Ret);
            changed.Add(cctor);
        }

        MethodDefinition clearM = td.Methods.FirstOrDefault(m => m.Name == "Clear" && m.HasBody);
        if (clearM != null)
        {
            clearM.Body = new MethodBody(clearM) { InitLocals = true };
            ILProcessor il = clearM.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, listClear);
            il.Append(done);
            changed.Add(clearM);
        }

        // Clean any nested <>c::.cctor so no Rewind markers remain
        foreach (TypeDefinition nt in td.NestedTypes)
        {
            MethodDefinition nc = nt.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.HasBody);
            if (nc != null)
            {
                nc.Body = new MethodBody(nc) { InitLocals = true };
                nc.Body.GetILProcessor().Emit(OpCodes.Ret);
                changed.Add(nc);
            }
        }

        log.Add(Tag + " repaired " + typeName + " (Get/Release/cctor)");
        return 1;
    }

    static int RepairTweenRunner(ModuleDefinition module, string runnerTypeName, string ifaceTypeName,
                                 ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType(runnerTypeName);
        TypeDefinition iface = module.GetType(ifaceTypeName);
        if (td == null || iface == null)
        {
            errors.Add(Tag + ": missing " + runnerTypeName + " or " + ifaceTypeName);
            return 0;
        }
        FieldDefinition fContainer = td.Fields.FirstOrDefault(f => f.Name == "m_CoroutineContainer");
        FieldDefinition fTween = td.Fields.FirstOrDefault(f => f.Name == "m_Tween");
        MethodDefinition mValid = iface.Methods.FirstOrDefault(m => m.Name == "ValidTarget");
        MethodDefinition mTweenVal = iface.Methods.FirstOrDefault(m => m.Name == "TweenValue");
        if (fContainer == null || fTween == null || mValid == null || mTweenVal == null)
        {
            errors.Add(Tag + ": " + runnerTypeName + " missing expected fields/interface methods");
            return 0;
        }

        GenericParameter tp = td.GenericParameters[0];
        var selfInst = new GenericInstanceType(td);
        selfInst.GenericArguments.Add(tp);
        var containerRef = new FieldReference(fContainer.Name, fContainer.FieldType, selfInst);
        var tweenRef = new FieldReference(fTween.Name, fTween.FieldType, selfInst);
        var objCtor = new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object) { HasThis = true };
        var stopCoro = new MethodReference("StopCoroutine", module.TypeSystem.Void, fContainer.FieldType) { HasThis = true };
        stopCoro.Parameters.Add(new ParameterDefinition(fTween.FieldType));

        int count = 0;

        MethodDefinition ctor = td.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.HasBody);
        if (ctor != null)
        {
            ctor.Body = new MethodBody(ctor) { InitLocals = true };
            ILProcessor il = ctor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, objCtor);
            il.Emit(OpCodes.Ret);
            changed.Add(ctor);
            count++;
        }

        MethodDefinition initM = td.Methods.FirstOrDefault(m => m.Name == "Init" && m.HasBody);
        if (initM != null)
        {
            initM.Body = new MethodBody(initM) { InitLocals = true };
            ILProcessor il = initM.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, containerRef);
            il.Emit(OpCodes.Ret);
            changed.Add(initM);
            count++;
        }

        MethodDefinition stopM = td.Methods.FirstOrDefault(m => m.Name == "StopTween" && m.HasBody);
        if (stopM != null)
        {
            stopM.Body = new MethodBody(stopM) { InitLocals = true };
            ILProcessor il = stopM.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            Instruction clearField = il.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, tweenRef);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, containerRef);
            il.Emit(OpCodes.Brfalse, clearField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, containerRef);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, tweenRef);
            il.Emit(OpCodes.Callvirt, stopCoro);
            il.Append(clearField);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stfld, tweenRef);
            il.Append(done);
            changed.Add(stopM);
            count++;
        }

        MethodDefinition startTween = td.Methods.FirstOrDefault(m => m.Name == "StartTween" && m.HasBody);
        if (startTween != null && stopM != null)
        {
            var stopRef = new MethodReference(stopM.Name, module.TypeSystem.Void, selfInst) { HasThis = true };
            startTween.Body = new MethodBody(startTween) { InitLocals = true };
            ILProcessor il = startTween.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, stopRef);
            il.Emit(OpCodes.Ldarga_S, startTween.Parameters[0]);
            il.Emit(OpCodes.Constrained, tp);
            il.Emit(OpCodes.Callvirt, mValid);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarga_S, startTween.Parameters[0]);
            il.Emit(OpCodes.Ldc_R4, 1.0f);
            il.Emit(OpCodes.Constrained, tp);
            il.Emit(OpCodes.Callvirt, mTweenVal);
            il.Append(done);
            changed.Add(startTween);
            count++;
        }

        MethodDefinition startCoro = td.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
        if (startCoro != null)
        {
            startCoro.Body = new MethodBody(startCoro) { InitLocals = true };
            ILProcessor il = startCoro.Body.GetILProcessor();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            changed.Add(startCoro);
            count++;
        }

        // Replace ldnull; throw stubs on nested <Start>d__2 state machine cleanly
        foreach (TypeDefinition nt in td.NestedTypes)
        {
            foreach (MethodDefinition nm in nt.Methods.Where(x => x.HasBody))
            {
                if (nm.IsConstructor && !nm.IsStatic)
                {
                    nm.Body = new MethodBody(nm) { InitLocals = true };
                    ILProcessor il = nm.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, objCtor);
                    il.Emit(OpCodes.Ret);
                    changed.Add(nm);
                    count++;
                }
                else
                {
                    nm.Body = new MethodBody(nm) { InitLocals = true };
                    ILProcessor il = nm.Body.GetILProcessor();
                    foreach (Instruction def in PlatformStubs.Default(nm.Body, nm.ReturnType))
                        il.Append(def);
                    il.Emit(OpCodes.Ret);
                    changed.Add(nm);
                    count++;
                }
            }
        }

        log.Add(Tag + " repaired " + runnerTypeName + " (" + count + " methods)");
        return count;
    }

    static int RepairSetPropertyUtility(ModuleDefinition module, string typeName,
                                        ISet<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType(typeName);
        if (td == null) { errors.Add(Tag + ": no type " + typeName); return 0; }
        int count = 0;

        var objEquals = new MethodReference("Equals", module.TypeSystem.Boolean, module.TypeSystem.Object) { HasThis = true };
        objEquals.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));

        MethodDefinition setStruct = td.Methods.FirstOrDefault(m => m.Name == "SetStruct" && m.HasBody && m.HasGenericParameters);
        if (setStruct != null)
        {
            GenericParameter tp = setStruct.GenericParameters[0];
            setStruct.Body = new MethodBody(setStruct) { InitLocals = true };
            ILProcessor il = setStruct.Body.GetILProcessor();
            Instruction notEqual = il.Create(OpCodes.Ldarg_0);

            // if (currentValue.Equals((object)newValue)) return false;
            // currentValue = newValue; return true;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Box, tp);
            il.Emit(OpCodes.Constrained, tp);
            il.Emit(OpCodes.Callvirt, objEquals);
            il.Emit(OpCodes.Brfalse, notEqual);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            il.Append(notEqual);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stobj, tp);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            changed.Add(setStruct);
            log.Add(Tag + " repaired " + typeName + "::SetStruct<T>");
            count++;
        }

        MethodDefinition setEqStruct = td.Methods.FirstOrDefault(m => m.Name == "SetEquatableStruct" && m.HasBody && m.HasGenericParameters);
        if (setEqStruct != null)
        {
            GenericParameter tp = setEqStruct.GenericParameters[0];
            MethodReference ieqEquals = null;
            foreach (Instruction ins in setEqStruct.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.Name == "Equals" && mr.DeclaringType.FullName.Contains("IEquatable"))
                {
                    ieqEquals = mr;
                    break;
                }
            }
            setEqStruct.Body = new MethodBody(setEqStruct) { InitLocals = true };
            ILProcessor il = setEqStruct.Body.GetILProcessor();
            Instruction notEqual = il.Create(OpCodes.Ldarg_0);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            if (ieqEquals != null)
            {
                il.Emit(OpCodes.Constrained, tp);
                il.Emit(OpCodes.Callvirt, ieqEquals);
            }
            else
            {
                il.Emit(OpCodes.Box, tp);
                il.Emit(OpCodes.Constrained, tp);
                il.Emit(OpCodes.Callvirt, objEquals);
            }
            il.Emit(OpCodes.Brfalse, notEqual);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            il.Append(notEqual);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stobj, tp);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            changed.Add(setEqStruct);
            log.Add(Tag + " repaired " + typeName + "::SetEquatableStruct<T>");
            count++;
        }

        return count;
    }

    static int RepairResourcesConvertObjects(ModuleDefinition module, ISet<MethodDefinition> changed,
                                             List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("UnityEngine.Resources");
        if (td == null) { errors.Add(Tag + ": no UnityEngine.Resources"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "ConvertObjects" && x.HasBody && x.HasGenericParameters);
        if (m == null) { errors.Add(Tag + ": no Resources::ConvertObjects<T>"); return 0; }

        GenericParameter tp = m.GenericParameters[0];
        var arrType = new ArrayType(tp);

        // if (rawObjects == null) return null;
        // T[] arr = new T[rawObjects.Length];
        // for (int i = 0; i < arr.Length; i++) arr[i] = rawObjects[i] as T;
        // return arr;
        m.Body = new MethodBody(m) { InitLocals = true };
        var vArr = new VariableDefinition(arrType);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        m.Body.Variables.Add(vArr);
        m.Body.Variables.Add(vI);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction notNull = il.Create(OpCodes.Ldarg_0);
        Instruction loopBody = il.Create(OpCodes.Ldloc, vArr);
        Instruction loopCond = il.Create(OpCodes.Ldloc, vI);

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
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Isinst, tp);
        il.Emit(OpCodes.Unbox_Any, tp);
        il.Emit(OpCodes.Stelem_Any, tp);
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
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired UnityEngine.Resources::ConvertObjects<T>");
        return 1;
    }

    static int RepairPostVhsProCtor(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("postVHSPro");
        if (td == null) { errors.Add(Tag + ": no type postVHSPro"); return 0; }
        MethodDefinition ctor = td.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.HasBody);
        FieldDefinition fCurves = td.Fields.FirstOrDefault(f => f.Name == "curvesData");
        if (ctor == null || fCurves == null) { errors.Add(Tag + ": postVHSPro missing .ctor or curvesData"); return 0; }

        MethodBody body = ctor.Body;
        var insns = body.Instructions;
        int stIdx = -1;
        for (int i = 0; i < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Stfld && insns[i].Operand == fCurves)
            {
                stIdx = i;
                break;
            }
        }
        if (stIdx < 6) { errors.Add(Tag + ": could not find curvesData stfld in postVHSPro::.ctor"); return 0; }

        // Pattern: ldstr "__native_0x1802390D0(...)"; call __Rewind::Opaque; stloc V1; ldarg.0; ldloc V1; call __Rewind::Reference; stfld curvesData
        int opIdx = -1;
        for (int i = stIdx - 1; i >= Math.Max(0, stIdx - 8); i--)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("0x1802390D0"))
            {
                opIdx = i;
                break;
            }
        }
        if (opIdx < 0) { errors.Add(Tag + ": could not find __native_0x1802390D0 in postVHSPro::.ctor"); return 0; }

        Repairs.Cleanup.LongBranches(body);
        var arr2d = new ArrayType(module.TypeSystem.Single, 2);
        var arr2dCtor = new MethodReference(".ctor", module.TypeSystem.Void, arr2d) { HasThis = true };
        arr2dCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        arr2dCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        // Nop [opIdx .. stIdx - 1] and insert: ldarg.0; ldc.i4.s 50; ldc.i4.3; newobj float[,]::.ctor(int, int) before stfld
        Instruction stIns = insns[stIdx];
        for (int i = opIdx; i < stIdx; i++)
        {
            insns[i].OpCode = OpCodes.Nop;
            insns[i].Operand = null;
        }
        ILProcessor il = body.GetILProcessor();
        il.InsertBefore(stIns, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(stIns, il.Create(OpCodes.Ldc_I4_S, (sbyte)50));
        il.InsertBefore(stIns, il.Create(OpCodes.Ldc_I4_3));
        il.InsertBefore(stIns, il.Create(OpCodes.Newobj, arr2dCtor));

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
        log.Add(Tag + " repaired postVHSPro::.ctor() -> curvesData = new float[50, 3]");
        return 1;
    }

    static int RepairColorGradingModel(ModuleDefinition module, ISet<MethodDefinition> changed,
                                       List<string> log, List<string> errors)
    {
        TypeDefinition cgm = module.GetType("UnityEngine.PostProcessing.ColorGradingModel");
        if (cgm == null) { errors.Add(Tag + ": no ColorGradingModel"); return 0; }
        TypeDefinition settingsTd = cgm.NestedTypes.FirstOrDefault(t => t.Name == "Settings");
        if (settingsTd == null) { errors.Add(Tag + ": no ColorGradingModel/Settings"); return 0; }

        int count = 0;

        // 1. Settings::get_defaultSettings(): drop redundant zero-memset (__native_0x1802517B0) on freshly initobj'd local
        MethodDefinition getDef = settingsTd.Methods.FirstOrDefault(m => m.Name == "get_defaultSettings" && m.HasBody);
        if (getDef != null)
        {
            var insns = getDef.Body.Instructions;
            int hits = 0;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("0x1802517B0"))
                {
                    var mr = insns[i + 1].Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Effect")
                    {
                        insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                        insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                        hits++;
                    }
                }
            }
            if (hits > 0)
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
                changed.Add(getDef);
                log.Add(Tag + " repaired ColorGradingModel/Settings::get_defaultSettings() (dropped redundant memset)");
                count++;
            }
        }

        // 2. ColorGradingModel::set_settings(Settings value) and Reset() (replace Rewind's unrecovered large-struct copies)
        FieldDefinition fSettings = cgm.Fields.FirstOrDefault(f => f.Name == "m_Settings");
        MethodDefinition onValidate = cgm.Methods.FirstOrDefault(m => m.Name == "OnValidate");
        MethodDefinition setSettings = cgm.Methods.FirstOrDefault(m => m.Name == "set_settings" && m.HasBody);
        MethodDefinition resetM = cgm.Methods.FirstOrDefault(m => m.Name == "Reset" && m.HasBody);
        if (fSettings != null && onValidate != null && setSettings != null)
        {
            setSettings.Body = new MethodBody(setSettings) { InitLocals = true };
            ILProcessor il = setSettings.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, fSettings);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, onValidate);
            il.Emit(OpCodes.Ret);
            changed.Add(setSettings);
            log.Add(Tag + " repaired ColorGradingModel::set_settings(Settings)");
            count++;
        }
        if (fSettings != null && onValidate != null && resetM != null && getDef != null)
        {
            resetM.Body = new MethodBody(resetM) { InitLocals = true };
            ILProcessor il = resetM.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, getDef);
            il.Emit(OpCodes.Stfld, fSettings);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, onValidate);
            il.Emit(OpCodes.Ret);
            changed.Add(resetM);
            log.Add(Tag + " repaired ColorGradingModel::Reset()");
            count++;
        }

        return count;
    }

    // Safe generic cast helper for unconstrained T:
    // Stack in: [object]; Stack out: [T] (returns default(T) if null or not T)
    static void EmitSafeAsT(MethodBody body, ILProcessor il, GenericParameter tp)
    {
        var vObj = new VariableDefinition(body.Method.Module.TypeSystem.Object);
        var vDef = new VariableDefinition(tp);
        body.Variables.Add(vObj);
        body.Variables.Add(vDef);
        Instruction isNull = il.Create(OpCodes.Ldloca, vDef);
        Instruction done = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Isinst, tp);
        il.Emit(OpCodes.Stloc, vObj);
        il.Emit(OpCodes.Ldloc, vObj);
        il.Emit(OpCodes.Brfalse, isNull);
        il.Emit(OpCodes.Ldloc, vObj);
        il.Emit(OpCodes.Unbox_Any, tp);
        il.Emit(OpCodes.Br, done);
        il.Append(isNull);
        il.Emit(OpCodes.Initobj, tp);
        il.Emit(OpCodes.Ldloc, vDef);
        il.Append(done);
    }

    static int RepairCoreModuleGaps(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        int n = 0;
        n += RepairResourcesConvertObjects(module, changed, log, errors);

        var typeType = new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary);
        var rthType = new TypeReference("System", "RuntimeTypeHandle", module, module.TypeSystem.CoreLibrary) { IsValueType = true };
        var getTypeFromHandle = new MethodReference("GetTypeFromHandle", typeType, typeType) { HasThis = false };
        getTypeFromHandle.Parameters.Add(new ParameterDefinition(rthType));

        // 1. UnityEngine.Object::GetInstanceID()
        TypeDefinition objTd = module.GetType("UnityEngine.Object");
        if (objTd != null)
        {
            MethodDefinition getId = objTd.Methods.FirstOrDefault(m => m.Name == "GetInstanceID" && m.HasBody);
            FieldDefinition fCached = objTd.Fields.FirstOrDefault(f => f.Name == "m_CachedPtr");
            FieldDefinition fOff = objTd.Fields.FirstOrDefault(f => f.Name == "OffsetOfInstanceIDInCPlusPlusObject");
            MethodDefinition getOff = objTd.Methods.FirstOrDefault(m => m.Name == "GetOffsetOfInstanceIDInCPlusPlusObject");
            if (getId != null && fCached != null && fOff != null && getOff != null)
            {
                var intPtrZero = new FieldReference("Zero", module.TypeSystem.IntPtr, module.TypeSystem.IntPtr);
                var intPtrEq = new MethodReference("op_Equality", module.TypeSystem.Boolean, module.TypeSystem.IntPtr) { HasThis = false };
                intPtrEq.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
                intPtrEq.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
                var marshalType = new TypeReference("System.Runtime.InteropServices", "Marshal", module, module.TypeSystem.CoreLibrary);
                var readInt32 = new MethodReference("ReadInt32", module.TypeSystem.Int32, marshalType) { HasThis = false };
                readInt32.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
                readInt32.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                getId.Body = new MethodBody(getId) { InitLocals = true };
                ILProcessor il = getId.Body.GetILProcessor();
                Instruction notZero = il.Create(OpCodes.Ldsfld, fOff);
                Instruction haveOff = il.Create(OpCodes.Ldarg_0);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fCached);
                il.Emit(OpCodes.Ldsfld, intPtrZero);
                il.Emit(OpCodes.Call, intPtrEq);
                il.Emit(OpCodes.Brfalse, notZero);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);

                il.Append(notZero);
                il.Emit(OpCodes.Ldc_I4_M1);
                il.Emit(OpCodes.Bne_Un, haveOff);
                il.Emit(OpCodes.Call, getOff);
                il.Emit(OpCodes.Stsfld, fOff);

                il.Append(haveOff);
                il.Emit(OpCodes.Ldfld, fCached);
                il.Emit(OpCodes.Ldsfld, fOff);
                il.Emit(OpCodes.Call, readInt32);
                il.Emit(OpCodes.Ret);
                changed.Add(getId);
                n++;
            }

            // Object::FindObjectOfType<T>()
            MethodDefinition findGen = objTd.Methods.FirstOrDefault(m => m.Name == "FindObjectOfType" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            MethodDefinition findNon = objTd.Methods.FirstOrDefault(m => m.Name == "FindObjectOfType" && !m.HasGenericParameters && m.Parameters.Count == 1);
            if (findGen != null && findNon != null)
            {
                GenericParameter tp = findGen.GenericParameters[0];
                findGen.Body = new MethodBody(findGen) { InitLocals = true };
                ILProcessor il = findGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, findNon);
                EmitSafeAsT(findGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(findGen);
                n++;
            }

            // Object::Instantiate<T>(...) overloads
            foreach (MethodDefinition instGen in objTd.Methods.Where(m => m.Name == "Instantiate" && m.HasGenericParameters && m.HasBody))
            {
                MethodDefinition instNon = objTd.Methods.FirstOrDefault(m =>
                    m.Name == "Instantiate" && !m.HasGenericParameters &&
                    m.Parameters.Count == instGen.Parameters.Count &&
                    m.Parameters[0].ParameterType.FullName == "UnityEngine.Object" &&
                    Enumerable.Range(1, m.Parameters.Count - 1).All(
                        k => m.Parameters[k].ParameterType.FullName == instGen.Parameters[k].ParameterType.FullName));
                if (instNon == null) continue;
                GenericParameter tp = instGen.GenericParameters[0];
                instGen.Body = new MethodBody(instGen) { InitLocals = true };
                ILProcessor il = instGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Box, tp);
                il.Emit(OpCodes.Isinst, objTd);
                for (int k = 1; k < instGen.Parameters.Count; k++)
                    il.Emit(OpCodes.Ldarg, instGen.Parameters[k]);
                il.Emit(OpCodes.Call, instNon);
                EmitSafeAsT(instGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(instGen);
                n++;
            }
        }

        // 2. UnityEngine.Resources::Load<T>(string) & GetBuiltinResource<T>(string)
        TypeDefinition resTd = module.GetType("UnityEngine.Resources");
        if (resTd != null)
        {
            MethodDefinition loadGen = resTd.Methods.FirstOrDefault(m => m.Name == "Load" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody);
            MethodDefinition loadNon = resTd.Methods.FirstOrDefault(m => m.Name == "Load" && !m.HasGenericParameters && m.Parameters.Count == 2);
            if (loadGen != null && loadNon != null)
            {
                GenericParameter tp = loadGen.GenericParameters[0];
                loadGen.Body = new MethodBody(loadGen) { InitLocals = true };
                ILProcessor il = loadGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, loadNon);
                EmitSafeAsT(loadGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(loadGen);
                n++;
            }

            MethodDefinition gbrGen = resTd.Methods.FirstOrDefault(m => m.Name == "GetBuiltinResource" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody);
            MethodDefinition gbrNon = resTd.Methods.FirstOrDefault(m => m.Name == "GetBuiltinResource" && !m.HasGenericParameters && m.Parameters.Count == 2);
            if (gbrGen != null && gbrNon != null)
            {
                GenericParameter tp = gbrGen.GenericParameters[0];
                gbrGen.Body = new MethodBody(gbrGen) { InitLocals = true };
                ILProcessor il = gbrGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, gbrNon);
                EmitSafeAsT(gbrGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(gbrGen);
                n++;
            }
        }

        // 3. UnityEngine.Component generic getters
        TypeDefinition compTd = module.GetType("UnityEngine.Component");
        if (compTd != null)
        {
            MethodDefinition getCompType = compTd.Methods.FirstOrDefault(m => m.Name == "GetComponent" && !m.HasGenericParameters && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type");
            MethodDefinition getCompGen = compTd.Methods.FirstOrDefault(m => m.Name == "GetComponent" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            if (getCompType != null && getCompGen != null)
            {
                GenericParameter tp = getCompGen.GenericParameters[0];
                getCompGen.Body = new MethodBody(getCompGen) { InitLocals = true };
                ILProcessor il = getCompGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, getCompType);
                EmitSafeAsT(getCompGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(getCompGen);
                n++;
            }

            MethodDefinition getChildTB = compTd.Methods.FirstOrDefault(m => m.Name == "GetComponentInChildren" && !m.HasGenericParameters && m.Parameters.Count == 2);
            MethodDefinition getChildGenB = compTd.Methods.FirstOrDefault(m => m.Name == "GetComponentInChildren" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody);
            MethodDefinition getChildGen0 = compTd.Methods.FirstOrDefault(m => m.Name == "GetComponentInChildren" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            if (getChildTB != null && getChildGenB != null)
            {
                GenericParameter tp = getChildGenB.GenericParameters[0];
                getChildGenB.Body = new MethodBody(getChildGenB) { InitLocals = true };
                ILProcessor il = getChildGenB.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, getChildTB);
                EmitSafeAsT(getChildGenB.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(getChildGenB);
                n++;
            }
            if (getChildTB != null && getChildGen0 != null)
            {
                GenericParameter tp = getChildGen0.GenericParameters[0];
                getChildGen0.Body = new MethodBody(getChildGen0) { InitLocals = true };
                ILProcessor il = getChildGen0.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, getChildTB);
                EmitSafeAsT(getChildGen0.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(getChildGen0);
                n++;
            }

            MethodDefinition getParT = compTd.Methods.FirstOrDefault(m => m.Name == "GetComponentInParent" && !m.HasGenericParameters && m.Parameters.Count == 1);
            MethodDefinition getParGen = compTd.Methods.FirstOrDefault(m => m.Name == "GetComponentInParent" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            if (getParT != null && getParGen != null)
            {
                GenericParameter tp = getParGen.GenericParameters[0];
                getParGen.Body = new MethodBody(getParGen) { InitLocals = true };
                ILProcessor il = getParGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, getParT);
                EmitSafeAsT(getParGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(getParGen);
                n++;
            }
        }

        // 4. UnityEngine.GameObject generic getters/adders
        TypeDefinition goTd = module.GetType("UnityEngine.GameObject");
        if (goTd != null)
        {
            MethodDefinition goGetCompT = goTd.Methods.FirstOrDefault(m => m.Name == "GetComponent" && !m.HasGenericParameters && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type");
            MethodDefinition goGetCompGen = goTd.Methods.FirstOrDefault(m => m.Name == "GetComponent" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            if (goGetCompT != null && goGetCompGen != null)
            {
                GenericParameter tp = goGetCompGen.GenericParameters[0];
                goGetCompGen.Body = new MethodBody(goGetCompGen) { InitLocals = true };
                ILProcessor il = goGetCompGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, goGetCompT);
                EmitSafeAsT(goGetCompGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(goGetCompGen);
                n++;
            }

            MethodDefinition goTryGet = goTd.Methods.FirstOrDefault(m => m.Name == "TryGetComponent" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody);
            if (goGetCompT != null && goTryGet != null)
            {
                GenericParameter tp = goTryGet.GenericParameters[0];
                goTryGet.Body = new MethodBody(goTryGet) { InitLocals = true };
                var vObj = new VariableDefinition(module.TypeSystem.Object);
                goTryGet.Body.Variables.Add(vObj);
                ILProcessor il = goTryGet.Body.GetILProcessor();
                Instruction notFound = il.Create(OpCodes.Ldarg_1);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, goGetCompT);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Stloc, vObj);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Brfalse, notFound);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, vObj);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Stobj, tp);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);

                il.Append(notFound);
                il.Emit(OpCodes.Initobj, tp);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                changed.Add(goTryGet);
                n++;
            }

            MethodDefinition goChildTB = goTd.Methods.FirstOrDefault(m => m.Name == "GetComponentInChildren" && !m.HasGenericParameters && m.Parameters.Count == 2);
            MethodDefinition goChildGenB = goTd.Methods.FirstOrDefault(m => m.Name == "GetComponentInChildren" && m.HasGenericParameters && m.Parameters.Count == 1 && m.HasBody);
            if (goChildTB != null && goChildGenB != null)
            {
                GenericParameter tp = goChildGenB.GenericParameters[0];
                goChildGenB.Body = new MethodBody(goChildGenB) { InitLocals = true };
                ILProcessor il = goChildGenB.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, goChildTB);
                EmitSafeAsT(goChildGenB.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(goChildGenB);
                n++;
            }

            MethodDefinition goAddT = goTd.Methods.FirstOrDefault(m => m.Name == "AddComponent" && !m.HasGenericParameters && m.Parameters.Count == 1);
            MethodDefinition goAddGen = goTd.Methods.FirstOrDefault(m => m.Name == "AddComponent" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            if (goAddT != null && goAddGen != null)
            {
                GenericParameter tp = goAddGen.GenericParameters[0];
                goAddGen.Body = new MethodBody(goAddGen) { InitLocals = true };
                ILProcessor il = goAddGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, goAddT);
                EmitSafeAsT(goAddGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(goAddGen);
                n++;
            }

            MethodDefinition goGetCompsInt = goTd.Methods.FirstOrDefault(m => m.Name == "GetComponentsInternal" && m.Parameters.Count == 6);
            if (goGetCompsInt != null)
            {
                Action<MethodDefinition, bool, bool, bool> fixArrayGetter = (m, recursive, hasIncArg, reverse) =>
                {
                    if (m == null || !m.HasBody) return;
                    GenericParameter tp = m.GenericParameters[0];
                    var arrT = new ArrayType(tp);
                    m.Body = new MethodBody(m) { InitLocals = true };
                    ILProcessor il = m.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldtoken, tp);
                    il.Emit(OpCodes.Call, getTypeFromHandle);
                    il.Emit(OpCodes.Ldc_I4_1); // useSearchTypeAsArrayReturnType
                    il.Emit(recursive ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    if (hasIncArg) il.Emit(OpCodes.Ldarg_1);
                    else il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(reverse ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Call, goGetCompsInt);
                    il.Emit(OpCodes.Isinst, arrT);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    n++;
                };
                fixArrayGetter(goTd.Methods.FirstOrDefault(m => m.Name == "GetComponents" && m.HasGenericParameters && m.Parameters.Count == 0), false, false, false);
                fixArrayGetter(goTd.Methods.FirstOrDefault(m => m.Name == "GetComponentsInChildren" && m.HasGenericParameters && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean), true, true, false);
                fixArrayGetter(goTd.Methods.FirstOrDefault(m => m.Name == "GetComponentsInParent" && m.HasGenericParameters && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean), true, true, true);
            }
        }

        // 5. UnityEngine.ScriptableObject::CreateInstance<T>()
        TypeDefinition soTd = module.GetType("UnityEngine.ScriptableObject");
        if (soTd != null)
        {
            MethodDefinition ciGen = soTd.Methods.FirstOrDefault(m => m.Name == "CreateInstance" && m.HasGenericParameters && m.Parameters.Count == 0 && m.HasBody);
            MethodDefinition ciNon = soTd.Methods.FirstOrDefault(m => m.Name == "CreateInstance" && !m.HasGenericParameters && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type");
            if (ciGen != null && ciNon != null)
            {
                GenericParameter tp = ciGen.GenericParameters[0];
                ciGen.Body = new MethodBody(ciGen) { InitLocals = true };
                ILProcessor il = ciGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldtoken, tp);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, ciNon);
                EmitSafeAsT(ciGen.Body, il, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(ciGen);
                n++;
            }
        }

        // 6. UnityEngine.NoAllocHelpers::ExtractArrayFromListT<T>(List<T>)
        TypeDefinition nahTd = module.GetType("UnityEngine.NoAllocHelpers");
        if (nahTd != null)
        {
            MethodDefinition exGen = nahTd.Methods.FirstOrDefault(m => m.Name == "ExtractArrayFromListT" && m.HasGenericParameters && m.HasBody);
            MethodDefinition exNon = nahTd.Methods.FirstOrDefault(m => m.Name == "ExtractArrayFromList" && !m.HasGenericParameters && m.Parameters.Count == 1);
            if (exGen != null && exNon != null)
            {
                GenericParameter tp = exGen.GenericParameters[0];
                exGen.Body = new MethodBody(exGen) { InitLocals = true };
                ILProcessor il = exGen.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, exNon);
                il.Emit(OpCodes.Castclass, new ArrayType(tp));
                il.Emit(OpCodes.Ret);
                changed.Add(exGen);
                n++;
            }
        }

        // 7. UnityEngine.Mathf::{Repeat, PingPong, DeltaAngle, LerpAngle, MoveTowardsAngle}
        TypeDefinition mfTd = module.GetType("UnityEngine.Mathf");
        if (mfTd != null)
        {
            MethodDefinition mFloor = mfTd.Methods.FirstOrDefault(m => m.Name == "Floor" && m.Parameters.Count == 1);
            MethodDefinition mClamp = mfTd.Methods.FirstOrDefault(m => m.Name == "Clamp" && m.Parameters.Count == 3 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Single);
            MethodDefinition mClamp01 = mfTd.Methods.FirstOrDefault(m => m.Name == "Clamp01" && m.Parameters.Count == 1);
            MethodDefinition mAbs = mfTd.Methods.FirstOrDefault(m => m.Name == "Abs" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.MetadataType == MetadataType.Single);
            MethodDefinition mMoveTow = mfTd.Methods.FirstOrDefault(m => m.Name == "MoveTowards" && m.Parameters.Count == 3);
            MethodDefinition mRepeat = mfTd.Methods.FirstOrDefault(m => m.Name == "Repeat" && m.HasBody);
            MethodDefinition mPingPong = mfTd.Methods.FirstOrDefault(m => m.Name == "PingPong" && m.HasBody);
            MethodDefinition mDeltaAng = mfTd.Methods.FirstOrDefault(m => m.Name == "DeltaAngle" && m.HasBody);
            MethodDefinition mLerpAng = mfTd.Methods.FirstOrDefault(m => m.Name == "LerpAngle" && m.HasBody);
            MethodDefinition mMoveAng = mfTd.Methods.FirstOrDefault(m => m.Name == "MoveTowardsAngle" && m.HasBody);

            // Both SmoothDampAngle overloads inline Repeat(target-current, 360).
            // The dividend is already on the stack for the final subtraction.
            var smoothAngles = mfTd.Methods.Where(m => m.Name == "SmoothDampAngle" && m.HasBody).ToArray();
            if (mFloor == null)
                errors.Add(Tag + ": missing Mathf.Floor for SmoothDampAngle");
            if (smoothAngles.Length != 2)
                errors.Add(Tag + ": expected two Mathf.SmoothDampAngle bodies, found " + smoothAngles.Length);
            else if (mFloor != null)
            {
                int repaired = 0;
                foreach (var smooth in smoothAngles)
                    repaired += RepairNativeFloats(smooth, new[] { "0x180257770" }, 1, i => new[] {
                        Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Ldc_R4, 360f),
                        Instruction.Create(OpCodes.Div), Instruction.Create(OpCodes.Call, mFloor)
                    }, changed, errors);
                n += repaired;
                if (repaired != 2)
                    errors.Add(Tag + ": expected two Mathf.SmoothDampAngle repairs, got " + repaired);
            }

            if (mRepeat != null && mFloor != null && mClamp != null)
            {
                // Clamp(t - Floor(t / length) * length, 0f, length)
                mRepeat.Body = new MethodBody(mRepeat) { InitLocals = true };
                ILProcessor il = mRepeat.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Div);
                il.Emit(OpCodes.Call, mFloor);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, mClamp);
                il.Emit(OpCodes.Ret);
                changed.Add(mRepeat);
                n++;
            }
            if (mPingPong != null && mRepeat != null && mAbs != null)
            {
                // t = Repeat(t, length * 2f); return length - Abs(t - length);
                mPingPong.Body = new MethodBody(mPingPong) { InitLocals = true };
                ILProcessor il = mPingPong.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_R4, 2f);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Call, mRepeat);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Call, mAbs);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Ret);
                changed.Add(mPingPong);
                n++;
            }
            if (mDeltaAng != null && mRepeat != null)
            {
                // float d = Repeat(target - current, 360f); if (d > 180f) d -= 360f; return d;
                mDeltaAng.Body = new MethodBody(mDeltaAng) { InitLocals = true };
                var vD = new VariableDefinition(module.TypeSystem.Single);
                mDeltaAng.Body.Variables.Add(vD);
                ILProcessor il = mDeltaAng.Body.GetILProcessor();
                Instruction retD = il.Create(OpCodes.Ldloc, vD);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Ldc_R4, 360f);
                il.Emit(OpCodes.Call, mRepeat);
                il.Emit(OpCodes.Stloc, vD);
                il.Emit(OpCodes.Ldloc, vD);
                il.Emit(OpCodes.Ldc_R4, 180f);
                il.Emit(OpCodes.Ble_Un, retD);
                il.Emit(OpCodes.Ldloc, vD);
                il.Emit(OpCodes.Ldc_R4, 360f);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Stloc, vD);
                il.Append(retD);
                il.Emit(OpCodes.Ret);
                changed.Add(mDeltaAng);
                n++;
            }
            if (mLerpAng != null && mRepeat != null && mClamp01 != null)
            {
                // float d = Repeat(b - a, 360f); if (d > 180f) d -= 360f; return a + d * Clamp01(t);
                mLerpAng.Body = new MethodBody(mLerpAng) { InitLocals = true };
                var vD = new VariableDefinition(module.TypeSystem.Single);
                mLerpAng.Body.Variables.Add(vD);
                ILProcessor il = mLerpAng.Body.GetILProcessor();
                Instruction calc = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Ldc_R4, 360f);
                il.Emit(OpCodes.Call, mRepeat);
                il.Emit(OpCodes.Stloc, vD);
                il.Emit(OpCodes.Ldloc, vD);
                il.Emit(OpCodes.Ldc_R4, 180f);
                il.Emit(OpCodes.Ble_Un, calc);
                il.Emit(OpCodes.Ldloc, vD);
                il.Emit(OpCodes.Ldc_R4, 360f);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Stloc, vD);
                il.Append(calc);
                il.Emit(OpCodes.Ldloc, vD);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Call, mClamp01);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ret);
                changed.Add(mLerpAng);
                n++;
            }
            if (mMoveAng != null && mDeltaAng != null && mMoveTow != null)
            {
                // float da = DeltaAngle(current, target);
                // if (-maxDelta < da && da < maxDelta) return target;
                // return MoveTowards(current, current + da, maxDelta);
                mMoveAng.Body = new MethodBody(mMoveAng) { InitLocals = true };
                var vDa = new VariableDefinition(module.TypeSystem.Single);
                mMoveAng.Body.Variables.Add(vDa);
                ILProcessor il = mMoveAng.Body.GetILProcessor();
                Instruction doMove = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, mDeltaAng);
                il.Emit(OpCodes.Stloc, vDa);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Neg);
                il.Emit(OpCodes.Ldloc, vDa);
                il.Emit(OpCodes.Bge_Un, doMove);
                il.Emit(OpCodes.Ldloc, vDa);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Bge_Un, doMove);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ret);
                il.Append(doMove);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vDa);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Call, mMoveTow);
                il.Emit(OpCodes.Ret);
                changed.Add(mMoveAng);
                n++;
            }
        }

        // 7b. UnityEngine.Matrix4x4::Scale(UnityEngine.Vector3)
        // Rewind left __Rewind.Opaque() in Matrix4x4.Scale, which breaks A* GridGraph.CalculateTransform().
        TypeDefinition m4Td = module.GetType("UnityEngine.Matrix4x4");
        TypeDefinition v3Td = module.GetType("UnityEngine.Vector3");
        if (m4Td == null || v3Td == null)
        {
            errors.Add(Tag + ": missing UnityEngine.Matrix4x4 or Vector3 for Scale repair");
        }
        else
        {
            MethodDefinition mScale = m4Td.Methods.FirstOrDefault(m =>
                m.IsStatic && m.Name == "Scale" && m.HasBody &&
                m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector3" &&
                m.ReturnType.FullName == "UnityEngine.Matrix4x4");
            FieldDefinition f00 = m4Td.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "m00");
            FieldDefinition f11 = m4Td.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "m11");
            FieldDefinition f22 = m4Td.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "m22");
            FieldDefinition f33 = m4Td.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "m33");
            FieldDefinition fVx = v3Td.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "x");
            FieldDefinition fVy = v3Td.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "y");
            FieldDefinition fVz = v3Td.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "z");
            if (mScale == null || f00 == null || f11 == null || f22 == null || f33 == null ||
                fVx == null || fVy == null || fVz == null)
            {
                errors.Add(Tag + ": missing Matrix4x4.Scale method or expected Matrix4x4/Vector3 fields");
            }
            else
            {
                mScale.Body = new MethodBody(mScale) { InitLocals = true };
                var vM = new VariableDefinition(m4Td);
                mScale.Body.Variables.Add(vM);
                ILProcessor il = mScale.Body.GetILProcessor();
                il.Emit(OpCodes.Ldloca, vM);
                il.Emit(OpCodes.Initobj, m4Td);
                il.Emit(OpCodes.Ldloca, vM);
                il.Emit(OpCodes.Ldarga_S, mScale.Parameters[0]);
                il.Emit(OpCodes.Ldfld, fVx);
                il.Emit(OpCodes.Stfld, f00);
                il.Emit(OpCodes.Ldloca, vM);
                il.Emit(OpCodes.Ldarga_S, mScale.Parameters[0]);
                il.Emit(OpCodes.Ldfld, fVy);
                il.Emit(OpCodes.Stfld, f11);
                il.Emit(OpCodes.Ldloca, vM);
                il.Emit(OpCodes.Ldarga_S, mScale.Parameters[0]);
                il.Emit(OpCodes.Ldfld, fVz);
                il.Emit(OpCodes.Stfld, f22);
                il.Emit(OpCodes.Ldloca, vM);
                il.Emit(OpCodes.Ldc_R4, 1f);
                il.Emit(OpCodes.Stfld, f33);
                il.Emit(OpCodes.Ldloc, vM);
                il.Emit(OpCodes.Ret);
                changed.Add(mScale);
                log.Add(Tag + " repaired UnityEngine.Matrix4x4::Scale(Vector3)");
                n++;
            }
        }

        // 8. UnityEngine.TextAsset::DecodeString(byte[] bytes)
        TypeDefinition taTd = module.GetType("UnityEngine.TextAsset");
        if (taTd != null)
        {
            MethodDefinition dec = taTd.Methods.FirstOrDefault(m => m.Name == "DecodeString" && m.HasBody);
            if (dec != null)
            {
                var encType = new TypeReference("System.Text", "Encoding", module, module.TypeSystem.CoreLibrary);
                var getUtf8 = new MethodReference("get_UTF8", encType, encType) { HasThis = false };
                var getStr = new MethodReference("GetString", module.TypeSystem.String, encType) { HasThis = true };
                getStr.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Byte)));
                getStr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                getStr.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                dec.Body = new MethodBody(dec) { InitLocals = true };
                var vOff = new VariableDefinition(module.TypeSystem.Int32);
                dec.Body.Variables.Add(vOff);
                ILProcessor il = dec.Body.GetILProcessor();

                Instruction retEmpty = il.Create(OpCodes.Ldstr, "");
                Instruction doDecode = il.Create(OpCodes.Call, getUtf8);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brfalse, retEmpty);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Brfalse, retEmpty);

                // int off = 0; if (bytes.Length >= 3 && bytes[0]==0xEF && bytes[1]==0xBB && bytes[2]==0xBF) off = 3;
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vOff);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Blt, doDecode);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldelem_U1);
                il.Emit(OpCodes.Ldc_I4, 0xEF);
                il.Emit(OpCodes.Bne_Un, doDecode);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ldelem_U1);
                il.Emit(OpCodes.Ldc_I4, 0xBB);
                il.Emit(OpCodes.Bne_Un, doDecode);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Ldelem_U1);
                il.Emit(OpCodes.Ldc_I4, 0xBF);
                il.Emit(OpCodes.Bne_Un, doDecode);
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Stloc, vOff);

                il.Append(doDecode);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vOff);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldlen);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Ldloc, vOff);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Callvirt, getStr);
                il.Emit(OpCodes.Ret);

                il.Append(retEmpty);
                il.Emit(OpCodes.Ret);

                changed.Add(dec);
                n++;
            }
        }

        // 9. UnityEngine.Events.UnityEvent`1::GetDelegate(UnityAction`1) & InvokableCall`1::{add,remove}_Delegate
        TypeDefinition ue1 = module.GetType("UnityEngine.Events.UnityEvent`1");
        TypeDefinition ic1 = module.GetType("UnityEngine.Events.InvokableCall`1");
        if (ue1 != null && ic1 != null)
        {
            MethodDefinition getDel = ue1.Methods.FirstOrDefault(
                m => m.Name == "GetDelegate" && m.HasBody && m.Parameters.Count == 1);
            MethodDefinition icCtorDef = ic1.Methods.FirstOrDefault(
                m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 1);
            if (getDel != null && icCtorDef != null)
            {
                var icInst = new GenericInstanceType(ic1);
                icInst.GenericArguments.Add(ue1.GenericParameters[0]);
                var icCtorRef = new MethodReference(".ctor", module.TypeSystem.Void, icInst) { HasThis = true };
                icCtorRef.Parameters.Add(new ParameterDefinition(icCtorDef.Parameters[0].ParameterType));

                getDel.Body = new MethodBody(getDel) { InitLocals = true };
                ILProcessor il = getDel.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Newobj, icCtorRef);
                il.Emit(OpCodes.Ret);
                changed.Add(getDel);
                n++;
            }

            FieldDefinition fDel = ic1.Fields.FirstOrDefault(f => f.Name == "Delegate");
            MethodDefinition addDel = ic1.Methods.FirstOrDefault(m => m.Name == "add_Delegate" && m.HasBody);
            MethodDefinition remDel = ic1.Methods.FirstOrDefault(m => m.Name == "remove_Delegate" && m.HasBody);
            if (fDel != null && addDel != null && remDel != null)
            {
                var icSelf = new GenericInstanceType(ic1);
                icSelf.GenericArguments.Add(ic1.GenericParameters[0]);
                var fDelRef = new FieldReference(fDel.Name, fDel.FieldType, icSelf);
                var delType = new TypeReference("System", "Delegate", module, module.TypeSystem.CoreLibrary);
                var delCombine = new MethodReference("Combine", delType, delType) { HasThis = false };
                delCombine.Parameters.Add(new ParameterDefinition(delType));
                delCombine.Parameters.Add(new ParameterDefinition(delType));
                var delRemove = new MethodReference("Remove", delType, delType) { HasThis = false };
                delRemove.Parameters.Add(new ParameterDefinition(delType));
                delRemove.Parameters.Add(new ParameterDefinition(delType));

                Action<MethodDefinition, MethodReference> fixIcEv = (m, op) =>
                {
                    m.Body = new MethodBody(m) { InitLocals = true };
                    ILProcessor il = m.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fDelRef);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Call, op);
                    il.Emit(OpCodes.Castclass, fDel.FieldType);
                    il.Emit(OpCodes.Stfld, fDelRef);
                    il.Emit(OpCodes.Ret);
                    changed.Add(m);
                    n++;
                };
                fixIcEv(addDel, delCombine);
                fixIcEv(remDel, delRemove);
            }
        }

        // 9b. UnityEngine.Events.InvokableCall`1..4::{.ctor(Object, MethodInfo), Invoke(Object[])}
        TypeDefinition bicTd = module.GetType("UnityEngine.Events.BaseInvokableCall");
        if (bicTd != null)
        {
            MethodDefinition bicCtor2 = bicTd.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 2);
            MethodDefinition bicAllow = bicTd.Methods.FirstOrDefault(m => m.Name == "AllowInvoke" && m.Parameters.Count == 1);
            MethodDefinition bicThrow = bicTd.Methods.FirstOrDefault(m => m.Name == "ThrowOnInvalidArg" && m.HasGenericParameters && m.Parameters.Count == 1);
            var delType = new TypeReference("System", "Delegate", module, module.TypeSystem.CoreLibrary);
            var miType = new TypeReference("System.Reflection", "MethodInfo", module, module.TypeSystem.CoreLibrary);
            var createDel = new MethodReference("CreateDelegate", delType, delType) { HasThis = false };
            createDel.Parameters.Add(new ParameterDefinition(typeType));
            createDel.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            createDel.Parameters.Add(new ParameterDefinition(miType));
            var argExType = new TypeReference("System", "ArgumentException", module, module.TypeSystem.CoreLibrary);
            var argExCtor = new MethodReference(".ctor", module.TypeSystem.Void, argExType) { HasThis = true };
            argExCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

            for (int arity = 1; arity <= 4; arity++)
            {
                TypeDefinition icTd = module.GetType("UnityEngine.Events.InvokableCall`" + arity);
                if (icTd == null || bicCtor2 == null || bicAllow == null || bicThrow == null) continue;
                FieldDefinition fDel = icTd.Fields.FirstOrDefault(f => f.Name == "Delegate");
                if (fDel == null) continue;
                var icSelf = new GenericInstanceType(icTd);
                foreach (var gp in icTd.GenericParameters) icSelf.GenericArguments.Add(gp);
                var fDelRef = new FieldReference(fDel.Name, fDel.FieldType, icSelf);
                var actGit = (GenericInstanceType)fDel.FieldType;
                TypeDefinition actTd = actGit.ElementType.Resolve();
                MethodDefinition actInvDef = actTd != null ? actTd.Methods.FirstOrDefault(x => x.Name == "Invoke") : null;
                if (actInvDef == null) continue;
                var actInvRef = new MethodReference("Invoke", module.TypeSystem.Void, actGit) { HasThis = true };
                foreach (var ap in actInvDef.Parameters) actInvRef.Parameters.Add(new ParameterDefinition(ap.ParameterType));

                MethodDefinition ctor2 = icTd.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 2 && m.HasBody);
                if (ctor2 != null)
                {
                    ctor2.Body = new MethodBody(ctor2) { InitLocals = true };
                    ILProcessor il = ctor2.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Call, bicCtor2);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldtoken, fDel.FieldType);
                    il.Emit(OpCodes.Call, getTypeFromHandle);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Call, createDel);
                    il.Emit(OpCodes.Castclass, fDel.FieldType);
                    il.Emit(OpCodes.Stfld, fDelRef);
                    il.Emit(OpCodes.Ret);
                    changed.Add(ctor2);
                    n++;
                }

                MethodDefinition invArr = icTd.Methods.FirstOrDefault(m => m.Name == "Invoke" && m.HasBody && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.IsArray);
                if (invArr != null)
                {
                    invArr.Body = new MethodBody(invArr) { InitLocals = true };
                    ILProcessor il = invArr.Body.GetILProcessor();
                    Instruction okLen = il.Create(OpCodes.Nop);
                    Instruction done = il.Create(OpCodes.Ret);

                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Ldc_I4, arity);
                    il.Emit(OpCodes.Beq, okLen);
                    il.Emit(OpCodes.Ldstr, "Passed argument 'args' is invalid size. Expected size is " + arity);
                    il.Emit(OpCodes.Newobj, argExCtor);
                    il.Emit(OpCodes.Throw);

                    il.Append(okLen);
                    for (int k = 0; k < arity; k++)
                    {
                        var throwInst = new GenericInstanceMethod(bicThrow);
                        throwInst.GenericArguments.Add(icTd.GenericParameters[k]);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldc_I4, k);
                        il.Emit(OpCodes.Ldelem_Ref);
                        il.Emit(OpCodes.Call, throwInst);
                    }
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fDelRef);
                    il.Emit(OpCodes.Call, bicAllow);
                    il.Emit(OpCodes.Brfalse, done);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fDelRef);
                    for (int k = 0; k < arity; k++)
                    {
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldc_I4, k);
                        il.Emit(OpCodes.Ldelem_Ref);
                        EmitSafeAsT(invArr.Body, il, icTd.GenericParameters[k]);
                    }
                    il.Emit(OpCodes.Callvirt, actInvRef);
                    il.Append(done);
                    changed.Add(invArr);
                    n++;
                }
            }
        }

        // 10. UnityEngine.Mesh::SetTrianglesImpl(...) (missing 8th arg `baseVertex`)
        TypeDefinition meshTd = module.GetType("UnityEngine.Mesh");
        if (meshTd != null)
        {
            MethodDefinition setTris = meshTd.Methods.FirstOrDefault(m => m.Name == "SetTrianglesImpl" && m.HasBody && m.Parameters.Count == 8);
            MethodDefinition chkRng = meshTd.Methods.FirstOrDefault(m => m.Name == "CheckIndicesArrayRange" && m.Parameters.Count == 3);
            MethodDefinition setInd = meshTd.Methods.FirstOrDefault(m => m.Name == "SetIndicesImpl" && m.Parameters.Count == 8);
            if (setTris != null && chkRng != null && setInd != null)
            {
                setTris.Body = new MethodBody(setTris) { InitLocals = true };
                ILProcessor il = setTris.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg, setTris.Parameters[3]); // trianglesArrayLength
                il.Emit(OpCodes.Ldarg, setTris.Parameters[4]); // start
                il.Emit(OpCodes.Ldarg, setTris.Parameters[5]); // length
                il.Emit(OpCodes.Call, chkRng);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg, setTris.Parameters[0]); // submesh
                il.Emit(OpCodes.Ldc_I4_0);                     // MeshTopology.Triangles
                il.Emit(OpCodes.Ldarg, setTris.Parameters[1]); // indicesFormat
                il.Emit(OpCodes.Ldarg, setTris.Parameters[2]); // triangles
                il.Emit(OpCodes.Ldarg, setTris.Parameters[4]); // start
                il.Emit(OpCodes.Ldarg, setTris.Parameters[5]); // length
                il.Emit(OpCodes.Ldarg, setTris.Parameters[6]); // calculateBounds
                il.Emit(OpCodes.Ldarg, setTris.Parameters[7]); // baseVertex
                il.Emit(OpCodes.Call, setInd);
                il.Emit(OpCodes.Ret);
                changed.Add(setTris);
                n++;
            }
        }

        // 11. UnityEngine.Events.UnityEventBase::FindMethod(PersistentCall) (replace __GetType with Type.GetType)
        TypeDefinition uebTd = module.GetType("UnityEngine.Events.UnityEventBase");
        TypeDefinition pcTd = module.GetType("UnityEngine.Events.PersistentCall");
        TypeDefinition acTd = module.GetType("UnityEngine.Events.ArgumentCache");
        if (uebTd != null && pcTd != null && acTd != null && objTd != null)
        {
            MethodDefinition find1 = uebTd.Methods.FirstOrDefault(
                m => m.Name == "FindMethod" && m.HasBody && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == pcTd.FullName);
            MethodDefinition find4 = uebTd.Methods.FirstOrDefault(
                m => m.Name == "FindMethod" && m.Parameters.Count == 4);
            MethodDefinition pcGetArgs = pcTd.Methods.FirstOrDefault(m => m.Name == "get_arguments");
            MethodDefinition pcGetTarget = pcTd.Methods.FirstOrDefault(m => m.Name == "get_target");
            MethodDefinition pcGetTargetName = pcTd.Methods.FirstOrDefault(m => m.Name == "get_targetAssemblyTypeName");
            MethodDefinition pcGetMethod = pcTd.Methods.FirstOrDefault(m => m.Name == "get_methodName");
            MethodDefinition pcGetMode = pcTd.Methods.FirstOrDefault(m => m.Name == "get_mode");
            MethodDefinition acGetArgType = acTd.Methods.FirstOrDefault(m => m.Name == "get_unityObjectArgumentAssemblyTypeName");
            MethodDefinition objNeq = objTd.Methods.FirstOrDefault(m => m.Name == "op_Inequality" && m.Parameters.Count == 2);

            if (find1 != null && find4 != null && pcGetArgs != null && pcGetTarget != null &&
                pcGetTargetName != null && pcGetMethod != null && pcGetMode != null &&
                acGetArgType != null && objNeq != null)
            {
                var strIsNullOrEmpty = new MethodReference("IsNullOrEmpty", module.TypeSystem.Boolean, module.TypeSystem.String) { HasThis = false };
                strIsNullOrEmpty.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
                var typeGetType = new MethodReference("GetType", typeType, typeType) { HasThis = false };
                typeGetType.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
                typeGetType.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                var objGetType = new MethodReference("GetType", typeType, module.TypeSystem.Object) { HasThis = true };

                find1.Body = new MethodBody(find1) { InitLocals = true };
                var vArgType = new VariableDefinition(typeType);
                var vTargetType = new VariableDefinition(typeType);
                var vArgName = new VariableDefinition(module.TypeSystem.String);
                find1.Body.Variables.Add(vArgType);
                find1.Body.Variables.Add(vTargetType);
                find1.Body.Variables.Add(vArgName);
                ILProcessor il = find1.Body.GetILProcessor();

                Instruction argDefault = il.Create(OpCodes.Ldtoken, objTd);
                Instruction afterArg = il.Create(OpCodes.Ldarg_1);
                Instruction targetByName = il.Create(OpCodes.Ldarg_1);
                Instruction doCall = il.Create(OpCodes.Ldarg_0);

                // string argName = call.arguments.unityObjectArgumentAssemblyTypeName;
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, pcGetArgs);
                il.Emit(OpCodes.Callvirt, acGetArgType);
                il.Emit(OpCodes.Stloc, vArgName);
                il.Emit(OpCodes.Ldloc, vArgName);
                il.Emit(OpCodes.Call, strIsNullOrEmpty);
                il.Emit(OpCodes.Brtrue, argDefault);
                il.Emit(OpCodes.Ldloc, vArgName);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, typeGetType);
                il.Emit(OpCodes.Stloc, vArgType);
                il.Emit(OpCodes.Ldloc, vArgType);
                il.Emit(OpCodes.Brtrue, afterArg);

                il.Append(argDefault);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Stloc, vArgType);

                // Type targetType = (call.target != null) ? call.target.GetType() : Type.GetType(call.targetAssemblyTypeName, false);
                il.Append(afterArg);
                il.Emit(OpCodes.Callvirt, pcGetTarget);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, objNeq);
                il.Emit(OpCodes.Brfalse, targetByName);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, pcGetTarget);
                il.Emit(OpCodes.Callvirt, objGetType);
                il.Emit(OpCodes.Stloc, vTargetType);
                il.Emit(OpCodes.Br, doCall);

                il.Append(targetByName);
                il.Emit(OpCodes.Callvirt, pcGetTargetName);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, typeGetType);
                il.Emit(OpCodes.Stloc, vTargetType);

                il.Append(doCall);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, pcGetMethod);
                il.Emit(OpCodes.Ldloc, vTargetType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, pcGetMode);
                il.Emit(OpCodes.Ldloc, vArgType);
                il.Emit(OpCodes.Callvirt, find4);
                il.Emit(OpCodes.Ret);

                changed.Add(find1);
                n++;
            }

            // 12. UnityEngine.Events.PersistentCall::GetObjectCall(Object, MethodInfo, ArgumentCache)
            MethodDefinition getObjCall = pcTd.Methods.FirstOrDefault(
                m => m.Name == "GetObjectCall" && m.HasBody && m.Parameters.Count == 3);
            if (getObjCall != null && acGetArgType != null)
            {
                var typeGetType = new MethodReference("GetType", typeType, typeType) { HasThis = false };
                typeGetType.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
                typeGetType.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

                MethodBody body = getObjCall.Body;
                var insns = body.Instructions;
                int gtIdx = -1;
                int refIdx = -1;
                for (int i = 0; i < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__GetType("))
                        gtIdx = i;
                    var mr = insns[i].Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Reference")
                        refIdx = i;
                }
                if (gtIdx > 0 && gtIdx + 10 < insns.Count && body.Variables.Count > 0)
                {
                    Repairs.Cleanup.LongBranches(body);
                    // Locate target after `stloc.0` (IL_0058)
                    int afterSt0 = -1;
                    for (int i = gtIdx; i < Math.Min(insns.Count, gtIdx + 20); i++)
                    {
                        if (insns[i].OpCode == OpCodes.Stloc_0) { afterSt0 = i + 1; break; }
                    }
                    if (afterSt0 > gtIdx && afterSt0 < insns.Count)
                    {
                        Instruction afterIns = insns[afterSt0];
                        for (int i = gtIdx; i < afterSt0; i++)
                        {
                            insns[i].OpCode = OpCodes.Nop;
                            insns[i].Operand = null;
                        }
                        if (refIdx > 0)
                        {
                            // Nop the dead `ldloc V4; call __Rewind::Reference; stloc.0; br` block at IL_016c..IL_0175
                            for (int i = Math.Max(0, refIdx - 2); i <= Math.Min(insns.Count - 1, refIdx + 2); i++)
                            {
                                insns[i].OpCode = OpCodes.Nop;
                                insns[i].Operand = null;
                            }
                        }
                        ILProcessor il = body.GetILProcessor();
                        Instruction cur = insns[gtIdx];
                        Instruction[] seq = new[]
                        {
                            il.Create(OpCodes.Ldarg_2),
                            il.Create(OpCodes.Callvirt, acGetArgType),
                            il.Create(OpCodes.Ldc_I4_0),
                            il.Create(OpCodes.Call, typeGetType),
                            il.Create(OpCodes.Stloc_0),
                            il.Create(OpCodes.Ldloc_0),
                            il.Create(OpCodes.Brtrue, afterIns),
                            il.Create(OpCodes.Ldtoken, objTd),
                            il.Create(OpCodes.Call, getTypeFromHandle),
                            il.Create(OpCodes.Stloc_0),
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
                        changed.Add(getObjCall);
                        n++;
                    }
                }
            }
        }

        // 13. UnityEngine.Transform::Rotate(Vector3 eulers, Space relativeTo)
        TypeDefinition trTd = module.GetType("UnityEngine.Transform");
        TypeDefinition quatTd = module.GetType("UnityEngine.Quaternion");
        TypeDefinition vec3Td = module.GetType("UnityEngine.Vector3");
        if (trTd != null && quatTd != null && vec3Td != null)
        {
            MethodDefinition rotM = trTd.Methods.FirstOrDefault(
                m => m.Name == "Rotate" && m.HasBody && m.Parameters.Count == 2 &&
                     m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector3" &&
                     m.Parameters[1].ParameterType.FullName == "UnityEngine.Space");
            MethodDefinition getLocalRot = trTd.Methods.FirstOrDefault(m => m.Name == "get_localRotation" && m.Parameters.Count == 0);
            MethodDefinition setLocalRot = trTd.Methods.FirstOrDefault(m => m.Name == "set_localRotation" && m.Parameters.Count == 1);
            MethodDefinition getRot = trTd.Methods.FirstOrDefault(m => m.Name == "get_rotation" && m.Parameters.Count == 0);
            MethodDefinition setRot = trTd.Methods.FirstOrDefault(m => m.Name == "set_rotation" && m.Parameters.Count == 1);
            MethodDefinition qEuler = quatTd.Methods.FirstOrDefault(
                m => m.Name == "Euler" && m.Parameters.Count == 3 &&
                     m.Parameters[0].ParameterType.FullName == "System.Single");
            MethodDefinition qInv = quatTd.Methods.FirstOrDefault(m => m.Name == "Inverse" && m.Parameters.Count == 1);
            MethodDefinition qMul = quatTd.Methods.FirstOrDefault(
                m => m.Name == "op_Multiply" && m.Parameters.Count == 2 &&
                     m.Parameters[0].ParameterType.FullName == "UnityEngine.Quaternion" &&
                     m.Parameters[1].ParameterType.FullName == "UnityEngine.Quaternion");
            FieldDefinition fVx = vec3Td.Fields.FirstOrDefault(f => f.Name == "x");
            FieldDefinition fVy = vec3Td.Fields.FirstOrDefault(f => f.Name == "y");
            FieldDefinition fVz = vec3Td.Fields.FirstOrDefault(f => f.Name == "z");

            if (rotM != null && getLocalRot != null && setLocalRot != null && getRot != null && setRot != null &&
                qEuler != null && qInv != null && qMul != null && fVx != null && fVy != null && fVz != null)
            {
                rotM.Body = new MethodBody(rotM) { InitLocals = true };
                var vQ = new VariableDefinition(quatTd);
                var vR = new VariableDefinition(quatTd);
                rotM.Body.Variables.Add(vQ);
                rotM.Body.Variables.Add(vR);
                ILProcessor il = rotM.Body.GetILProcessor();

                Instruction worldBranch = il.Create(OpCodes.Ldarg_0);

                // Quaternion q = Quaternion.Euler(eulers.x, eulers.y, eulers.z);
                il.Emit(OpCodes.Ldarga_S, rotM.Parameters[0]);
                il.Emit(OpCodes.Ldfld, fVx);
                il.Emit(OpCodes.Ldarga_S, rotM.Parameters[0]);
                il.Emit(OpCodes.Ldfld, fVy);
                il.Emit(OpCodes.Ldarga_S, rotM.Parameters[0]);
                il.Emit(OpCodes.Ldfld, fVz);
                il.Emit(OpCodes.Call, qEuler);
                il.Emit(OpCodes.Stloc, vQ);

                // if (relativeTo == Space.Self [1]) localRotation = localRotation * q;
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Bne_Un, worldBranch);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getLocalRot);
                il.Emit(OpCodes.Ldloc, vQ);
                il.Emit(OpCodes.Call, qMul);
                il.Emit(OpCodes.Call, setLocalRot);
                il.Emit(OpCodes.Ret);

                // else { Quaternion r = rotation; rotation = r * (Quaternion.Inverse(r) * q * r); }
                il.Append(worldBranch);
                il.Emit(OpCodes.Call, getRot);
                il.Emit(OpCodes.Stloc, vR);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vR);
                il.Emit(OpCodes.Ldloc, vR);
                il.Emit(OpCodes.Call, qInv);
                il.Emit(OpCodes.Ldloc, vQ);
                il.Emit(OpCodes.Call, qMul);
                il.Emit(OpCodes.Ldloc, vR);
                il.Emit(OpCodes.Call, qMul);
                il.Emit(OpCodes.Call, qMul);
                il.Emit(OpCodes.Call, setRot);
                il.Emit(OpCodes.Ret);

                changed.Add(rotM);
                n++;
            }
        }

        log.Add(Tag + " repaired UnityEngine.CoreModule generic/native gaps (" + n + " methods)");
        return n;
    }

    // Mesh returns the native channel as T[]. Keep the access check, missing
    // channel fallback and null branch when restoring the generic type test.
    static int RepairMeshChannelArray(ModuleDefinition module, ISet<MethodDefinition> changed,
                                      List<string> log, List<string> errors)
    {
        var mesh = module.GetType("UnityEngine.Mesh");
        var method = mesh == null ? null : UniqueOrNull(mesh.Methods, m => m.HasBody &&
            m.Name == "GetAllocArrayFromChannel" && m.Parameters.Count == 3 &&
            m.GenericParameters.Count == 1 && m.ReturnType is ArrayType &&
            ((ArrayType)m.ReturnType).ElementType == m.GenericParameters[0]);
        var code = method == null ? null : method.Body.Instructions;
        var site = code == null ? null : UniqueOrNull(code,
            ins => ins.OpCode == OpCodes.Ldstr && ((string)ins.Operand).StartsWith("__IsInst(", StringComparison.Ordinal));
        int i = site == null ? -1 : code.IndexOf(site);
        if (i < 0 || i + 5 >= code.Count || method.Body.Variables.Count < 4 ||
            method.Body.Variables[2].VariableType.FullName != "System.Array" ||
            !code.Any(ins => ins.OpCode == OpCodes.Callvirt &&
                ((MethodReference)ins.Operand).Name == "GetAllocArrayFromChannelImpl" &&
                ins.Next != null && ins.Next.OpCode == OpCodes.Stloc_2) ||
            !IsFrameCall(code[i + 1]) || code[i + 2].OpCode != OpCodes.Stloc_3 ||
            code[i + 3].OpCode != OpCodes.Ldloc_3 || code[i + 4].OpCode != OpCodes.Call ||
            Convert.ToString(code[i + 4].Operand) != "T __Rewind::Reference<T[]>(System.Int64)" ||
            code[i + 5].OpCode != OpCodes.Stloc_0)
        {
            errors.Add(Tag + ": expected generic mesh channel array conversion");
            return 0;
        }
        ClearInstructions(method.Body, i, 5);
        site.OpCode = OpCodes.Ldloc_2;
        site.Next.OpCode = OpCodes.Isinst;
        site.Next.Operand = method.ReturnType;
        ClearRewindNote(method.Body);
        changed.Add(method);
        log.Add(Tag + " restored generic Mesh.GetAllocArrayFromChannel array type test");
        return 1;
    }

    static int RepairUiGraphicAndClipping(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        int n = 0;

        // 1. UnityEngine.UI.Graphic::UpdateGeometry()
        TypeDefinition graphic = module.GetType("UnityEngine.UI.Graphic");
        if (graphic != null)
        {
            MethodDefinition updGeo = graphic.Methods.FirstOrDefault(m => m.Name == "UpdateGeometry" && m.HasBody);
            MethodDefinition getLegacy = graphic.Methods.FirstOrDefault(m => m.Name == "get_useLegacyMeshGeneration");
            MethodDefinition doLegacy = graphic.Methods.FirstOrDefault(m => m.Name == "DoLegacyMeshGeneration");
            MethodDefinition doMesh = graphic.Methods.FirstOrDefault(m => m.Name == "DoMeshGeneration");
            if (updGeo != null && getLegacy != null && doLegacy != null && doMesh != null)
            {
                updGeo.Body = new MethodBody(updGeo) { InitLocals = true };
                ILProcessor il = updGeo.Body.GetILProcessor();
                Instruction useModern = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getLegacy);
                il.Emit(OpCodes.Brfalse, useModern);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, doLegacy);
                il.Emit(OpCodes.Ret);
                il.Append(useModern);
                il.Emit(OpCodes.Call, doMesh);
                il.Emit(OpCodes.Ret);
                changed.Add(updGeo);
                log.Add(Tag + " repaired UnityEngine.UI.Graphic::UpdateGeometry()");
                n++;
            }
        }

        // 2. UnityEngine.UI.Collections.IndexedSet`1::RemoveAt(int index)
        TypeDefinition iset = module.GetType("UnityEngine.UI.Collections.IndexedSet`1");
        if (iset != null)
        {
            MethodDefinition remAt = iset.Methods.FirstOrDefault(m => m.Name == "RemoveAt" && m.HasBody);
            FieldDefinition fList = iset.Fields.FirstOrDefault(f => f.Name == "m_List");
            FieldDefinition fDict = iset.Fields.FirstOrDefault(f => f.Name == "m_Dictionary");
            if (remAt != null && fList != null && fDict != null)
            {
                GenericParameter tp = iset.GenericParameters[0];
                var selfInst = new GenericInstanceType(iset);
                selfInst.GenericArguments.Add(tp);
                var listFieldRef = new FieldReference(fList.Name, fList.FieldType, selfInst);
                var dictFieldRef = new FieldReference(fDict.Name, fDict.FieldType, selfInst);

                var listInst = (GenericInstanceType)fList.FieldType;
                var listElemTp = new GenericParameter("T", listInst.ElementType);
                if (!listInst.ElementType.HasGenericParameters) listInst.ElementType.GenericParameters.Add(listElemTp);
                else listElemTp = listInst.ElementType.GenericParameters[0];
                var listGetItem = new MethodReference("get_Item", listElemTp, listInst) { HasThis = true };
                listGetItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                var listSetItem = new MethodReference("set_Item", module.TypeSystem.Void, listInst) { HasThis = true };
                listSetItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                listSetItem.Parameters.Add(new ParameterDefinition(listElemTp));
                var listCount = new MethodReference("get_Count", module.TypeSystem.Int32, listInst) { HasThis = true };
                var listRemoveAt = new MethodReference("RemoveAt", module.TypeSystem.Void, listInst) { HasThis = true };
                listRemoveAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                var dictInst = (GenericInstanceType)fDict.FieldType;
                while (dictInst.ElementType.GenericParameters.Count < 2)
                    dictInst.ElementType.GenericParameters.Add(new GenericParameter("T" + dictInst.ElementType.GenericParameters.Count, dictInst.ElementType));
                var dictKeyTp = dictInst.ElementType.GenericParameters[0];
                var dictValTp = dictInst.ElementType.GenericParameters[1];
                var dictRemove = new MethodReference("Remove", module.TypeSystem.Boolean, dictInst) { HasThis = true };
                dictRemove.Parameters.Add(new ParameterDefinition(dictKeyTp));
                var dictSetItem = new MethodReference("set_Item", module.TypeSystem.Void, dictInst) { HasThis = true };
                dictSetItem.Parameters.Add(new ParameterDefinition(dictKeyTp));
                dictSetItem.Parameters.Add(new ParameterDefinition(dictValTp));

                remAt.Body = new MethodBody(remAt) { InitLocals = true };
                var vItem = new VariableDefinition(tp);
                var vLastIdx = new VariableDefinition(module.TypeSystem.Int32);
                var vLast = new VariableDefinition(tp);
                remAt.Body.Variables.Add(vItem);
                remAt.Body.Variables.Add(vLastIdx);
                remAt.Body.Variables.Add(vLast);
                ILProcessor il = remAt.Body.GetILProcessor();
                Instruction removeTail = il.Create(OpCodes.Ldarg_0);

                // T item = m_List[index]; m_Dictionary.Remove(item);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, listFieldRef);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, listGetItem);
                il.Emit(OpCodes.Stloc, vItem);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, dictFieldRef);
                il.Emit(OpCodes.Ldloc, vItem);
                il.Emit(OpCodes.Callvirt, dictRemove);
                il.Emit(OpCodes.Pop);

                // int lastIdx = m_List.Count - 1;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, listFieldRef);
                il.Emit(OpCodes.Callvirt, listCount);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Sub);
                il.Emit(OpCodes.Stloc, vLastIdx);

                // if (index != lastIdx) { T last = m_List[lastIdx]; m_List[index] = last; m_Dictionary[last] = index; }
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, vLastIdx);
                il.Emit(OpCodes.Beq, removeTail);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, listFieldRef);
                il.Emit(OpCodes.Ldloc, vLastIdx);
                il.Emit(OpCodes.Callvirt, listGetItem);
                il.Emit(OpCodes.Stloc, vLast);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, listFieldRef);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloc, vLast);
                il.Emit(OpCodes.Callvirt, listSetItem);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, dictFieldRef);
                il.Emit(OpCodes.Ldloc, vLast);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, dictSetItem);

                // m_List.RemoveAt(lastIdx);
                il.Append(removeTail);
                il.Emit(OpCodes.Ldfld, listFieldRef);
                il.Emit(OpCodes.Ldloc, vLastIdx);
                il.Emit(OpCodes.Callvirt, listRemoveAt);
                il.Emit(OpCodes.Ret);

                changed.Add(remAt);
                log.Add(Tag + " repaired UnityEngine.UI.Collections.IndexedSet`1::RemoveAt(int)");
                n++;
            }
        }

        // 3. UnityEngine.UI.RectMask2D::PerformClipping()
        TypeDefinition rm2d = module.GetType("UnityEngine.UI.RectMask2D");
        if (rm2d != null)
        {
            MethodDefinition perf = rm2d.Methods.FirstOrDefault(m => m.Name == "PerformClipping" && m.HasBody);
            FieldDefinition fClipTargets = rm2d.Fields.FirstOrDefault(f => f.Name == "m_ClipTargets");
            FieldDefinition fMaskTargets = rm2d.Fields.FirstOrDefault(f => f.Name == "m_MaskableTargets");
            FieldDefinition fRecalc = rm2d.Fields.FirstOrDefault(f => f.Name == "m_ShouldRecalculateClipRects");
            FieldDefinition fClippers = rm2d.Fields.FirstOrDefault(f => f.Name == "m_Clippers");
            FieldDefinition fLastRect = rm2d.Fields.FirstOrDefault(f => f.Name == "m_LastClipRectCanvasSpace");
            FieldDefinition fForce = rm2d.Fields.FirstOrDefault(f => f.Name == "m_ForceClip");
            MethodDefinition getCanvas = rm2d.Methods.FirstOrDefault(m => m.Name == "get_Canvas");
            MethodDefinition updSoft = rm2d.Methods.FirstOrDefault(m => m.Name == "UpdateClipSoftness");
            TypeDefinition clippingTd = module.GetType("UnityEngine.UI.Clipping");
            TypeDefinition maskUtilTd = module.GetType("UnityEngine.UI.MaskUtilities");
            TypeDefinition iclipTd = module.GetType("UnityEngine.UI.IClippable");
            TypeDefinition maskGraphicTd = module.GetType("UnityEngine.UI.MaskableGraphic");
            MethodDefinition findRect = clippingTd != null ? clippingTd.Methods.FirstOrDefault(m => m.Name == "FindCullAndClipWorldRect") : null;
            MethodDefinition getMasks = maskUtilTd != null ? maskUtilTd.Methods.FirstOrDefault(m => m.Name == "GetRectMasksForClip") : null;
            MethodDefinition icSetRect = iclipTd != null ? iclipTd.Methods.FirstOrDefault(m => m.Name == "SetClipRect") : null;
            MethodDefinition icCull = iclipTd != null ? iclipTd.Methods.FirstOrDefault(m => m.Name == "Cull") : null;
            MethodDefinition mgSetRect = maskGraphicTd != null ? maskGraphicTd.Methods.FirstOrDefault(m => m.Name == "SetClipRect") : null;
            MethodDefinition mgCull = maskGraphicTd != null ? maskGraphicTd.Methods.FirstOrDefault(m => m.Name == "Cull") : null;

            if (perf != null && fClipTargets != null && fMaskTargets != null && fRecalc != null &&
                fClippers != null && fLastRect != null && fForce != null && getCanvas != null &&
                updSoft != null && findRect != null && getMasks != null &&
                icSetRect != null && icCull != null && mgSetRect != null && mgCull != null)
            {
                MethodReference objEq = FindCall(perf, "System.Boolean UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)");
                if (objEq == null)
                {
                    IMetadataScope coreScope = module.AssemblyReferences.First(a => a.Name == "UnityEngine.CoreModule");
                    var uObj = new TypeReference("UnityEngine", "Object", module, coreScope);
                    objEq = new MethodReference("op_Equality", module.TypeSystem.Boolean, uObj) { HasThis = false };
                    objEq.Parameters.Add(new ParameterDefinition(uObj));
                    objEq.Parameters.Add(new ParameterDefinition(uObj));
                }

                // Use HashSet<T>.CopyTo(T[] array) + simple indexed loop (avoids HashSet.Enumerator layout issues completely)
                var hsClip = (GenericInstanceType)fClipTargets.FieldType;
                var hsMask = (GenericInstanceType)fMaskTargets.FieldType;
                if (!hsClip.ElementType.HasGenericParameters)
                    hsClip.ElementType.GenericParameters.Add(new GenericParameter("T", hsClip.ElementType));
                var hsTp = hsClip.ElementType.GenericParameters[0];

                var hsClipCount = new MethodReference("get_Count", module.TypeSystem.Int32, hsClip) { HasThis = true };
                var hsClipCopyTo = new MethodReference("CopyTo", module.TypeSystem.Void, hsClip) { HasThis = true };
                hsClipCopyTo.Parameters.Add(new ParameterDefinition(new ArrayType(hsTp)));

                var hsMaskCount = new MethodReference("get_Count", module.TypeSystem.Int32, hsMask) { HasThis = true };
                var hsMaskCopyTo = new MethodReference("CopyTo", module.TypeSystem.Void, hsMask) { HasThis = true };
                hsMaskCopyTo.Parameters.Add(new ParameterDefinition(new ArrayType(hsTp)));

                perf.Body = new MethodBody(perf) { InitLocals = true };
                var vValid = new VariableDefinition(module.TypeSystem.Boolean);
                var vRect = new VariableDefinition(fLastRect.FieldType);
                var vCnt = new VariableDefinition(module.TypeSystem.Int32);
                var vI = new VariableDefinition(module.TypeSystem.Int32);
                var vClipArr = new VariableDefinition(new ArrayType(iclipTd));
                var vMaskArr = new VariableDefinition(new ArrayType(maskGraphicTd));
                perf.Body.Variables.Add(vValid);
                perf.Body.Variables.Add(vRect);
                perf.Body.Variables.Add(vCnt);
                perf.Body.Variables.Add(vI);
                perf.Body.Variables.Add(vClipArr);
                perf.Body.Variables.Add(vMaskArr);

                ILProcessor il = perf.Body.GetILProcessor();
                Instruction done = il.Create(OpCodes.Ret);
                Instruction afterRecalc = il.Create(OpCodes.Ldarg_0);
                Instruction doMaskTargets = il.Create(OpCodes.Ldarg_0);

                // if (Canvas == null) return;
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getCanvas);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, objEq);
                il.Emit(OpCodes.Brtrue, done);

                // if (m_ShouldRecalculateClipRects) { MaskUtilities.GetRectMasksForClip(this, m_Clippers); m_ShouldRecalculateClipRects = false; }
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fRecalc);
                il.Emit(OpCodes.Brfalse, afterRecalc);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fClippers);
                il.Emit(OpCodes.Call, getMasks);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stfld, fRecalc);

                // Rect rect = Clipping.FindCullAndClipWorldRect(m_Clippers, out valid);
                il.Append(afterRecalc);
                il.Emit(OpCodes.Ldfld, fClippers);
                il.Emit(OpCodes.Ldloca, vValid);
                il.Emit(OpCodes.Call, findRect);
                il.Emit(OpCodes.Stloc, vRect);

                // Update softness and apply SetClipRect + Cull to all targets
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vRect);
                il.Emit(OpCodes.Stfld, fLastRect);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stfld, fForce);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, updSoft);

                // m_ClipTargets loop
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fClipTargets);
                il.Emit(OpCodes.Callvirt, hsClipCount);
                il.Emit(OpCodes.Stloc, vCnt);
                il.Emit(OpCodes.Ldloc, vCnt);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ble, doMaskTargets);
                il.Emit(OpCodes.Ldloc, vCnt);
                il.Emit(OpCodes.Newarr, iclipTd);
                il.Emit(OpCodes.Stloc, vClipArr);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fClipTargets);
                il.Emit(OpCodes.Ldloc, vClipArr);
                il.Emit(OpCodes.Callvirt, hsClipCopyTo);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vI);
                Instruction clipCond = il.Create(OpCodes.Ldloc, vI);
                Instruction clipBody = il.Create(OpCodes.Ldloc, vClipArr);
                il.Emit(OpCodes.Br, clipCond);
                il.Append(clipBody);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Ldloc, vRect);
                il.Emit(OpCodes.Ldloc, vValid);
                il.Emit(OpCodes.Callvirt, icSetRect);
                il.Emit(OpCodes.Ldloc, vClipArr);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Ldloc, vRect);
                il.Emit(OpCodes.Ldloc, vValid);
                il.Emit(OpCodes.Callvirt, icCull);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vI);
                il.Append(clipCond);
                il.Emit(OpCodes.Ldloc, vCnt);
                il.Emit(OpCodes.Blt, clipBody);

                // m_MaskableTargets loop
                il.Append(doMaskTargets);
                il.Emit(OpCodes.Ldfld, fMaskTargets);
                il.Emit(OpCodes.Callvirt, hsMaskCount);
                il.Emit(OpCodes.Stloc, vCnt);
                il.Emit(OpCodes.Ldloc, vCnt);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ble, done);
                il.Emit(OpCodes.Ldloc, vCnt);
                il.Emit(OpCodes.Newarr, maskGraphicTd);
                il.Emit(OpCodes.Stloc, vMaskArr);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fMaskTargets);
                il.Emit(OpCodes.Ldloc, vMaskArr);
                il.Emit(OpCodes.Callvirt, hsMaskCopyTo);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vI);
                Instruction maskCond = il.Create(OpCodes.Ldloc, vI);
                Instruction maskBody = il.Create(OpCodes.Ldloc, vMaskArr);
                il.Emit(OpCodes.Br, maskCond);
                il.Append(maskBody);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Ldloc, vRect);
                il.Emit(OpCodes.Ldloc, vValid);
                il.Emit(OpCodes.Callvirt, mgSetRect);
                il.Emit(OpCodes.Ldloc, vMaskArr);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Ldloc, vRect);
                il.Emit(OpCodes.Ldloc, vValid);
                il.Emit(OpCodes.Callvirt, mgCull);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vI);
                il.Append(maskCond);
                il.Emit(OpCodes.Ldloc, vCnt);
                il.Emit(OpCodes.Blt, maskBody);

                il.Append(done);
                changed.Add(perf);
                log.Add(Tag + " repaired UnityEngine.UI.RectMask2D::PerformClipping()");
                n++;
            }
        }

        // 4. UnityEngine.UI.CanvasUpdateRegistry::PerformUpdate(): fix the 2 catch (Exception) blocks
        TypeDefinition cur = module.GetType("UnityEngine.UI.CanvasUpdateRegistry");
        if (cur != null)
        {
            MethodDefinition perfUpd = cur.Methods.FirstOrDefault(m => m.Name == "PerformUpdate" && m.HasBody);
            if (perfUpd != null && perfUpd.Body.ExceptionHandlers.Count >= 2)
            {
                MethodBody body = perfUpd.Body;
                var insns = body.Instructions;
                Repairs.Cleanup.LongBranches(body);
                int fixedCatches = 0;
                foreach (ExceptionHandler eh in body.ExceptionHandlers)
                {
                    if (eh.HandlerType != ExceptionHandlerType.Catch || eh.HandlerStart == null) continue;
                    int sIdx = insns.IndexOf(eh.HandlerStart);
                    int eIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
                    if (sIdx < 0 || eIdx <= sIdx) continue;
                    Instruction first = insns[sIdx];
                    var exVar = first.Operand as VariableDefinition;
                    if (exVar == null) continue;

                    // Locate Debug.LogException and the following leave inside this catch block.
                    int logIdx = -1;
                    int leaveIdx = -1;
                    for (int i = sIdx + 1; i < eIdx; i++)
                    {
                        var mr = insns[i].Operand as MethodReference;
                        if (mr != null && mr.Name == "LogException") logIdx = i;
                        if (logIdx >= 0 && (insns[i].OpCode == OpCodes.Leave || insns[i].OpCode == OpCodes.Leave_S))
                        {
                            leaveIdx = i;
                            break;
                        }
                    }
                    if (logIdx < 0 || leaveIdx < 0) continue;
                    var logCall = (MethodReference)insns[logIdx].Operand;
                    var leaveTarget = (Instruction)insns[leaveIdx].Operand;

                    // Keep the two instructions just before `leave` if they are `ldloc X; stloc Y` (loop counter/index restore)
                    Instruction restoreLd = null, restoreSt = null;
                    if (leaveIdx >= sIdx + 3 &&
                        insns[leaveIdx - 1].OpCode.Name.StartsWith("stloc", StringComparison.Ordinal) &&
                        insns[leaveIdx - 2].OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal))
                    {
                        restoreLd = Instruction.Create(OpCodes.Nop);
                        restoreLd.OpCode = insns[leaveIdx - 2].OpCode;
                        restoreLd.Operand = insns[leaveIdx - 2].Operand;
                        restoreSt = Instruction.Create(OpCodes.Nop);
                        restoreSt.OpCode = insns[leaveIdx - 1].OpCode;
                        restoreSt.Operand = insns[leaveIdx - 1].Operand;
                    }

                    for (int i = sIdx + 1; i < eIdx; i++)
                    {
                        insns[i].OpCode = OpCodes.Nop;
                        insns[i].Operand = null;
                    }
                    ILProcessor il = body.GetILProcessor();
                    Instruction c = first;
                    var seq = new List<Instruction>
                    {
                        il.Create(OpCodes.Ldloc, exVar),
                        il.Create(OpCodes.Ldnull),
                        il.Create(OpCodes.Call, logCall),
                    };
                    if (restoreLd != null && restoreSt != null)
                    {
                        seq.Add(restoreLd);
                        seq.Add(restoreSt);
                    }
                    seq.Add(il.Create(OpCodes.Leave, leaveTarget));
                    foreach (Instruction ins in seq)
                    {
                        il.InsertAfter(c, ins);
                        c = ins;
                    }
                    fixedCatches++;
                }
                if (fixedCatches > 0)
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
                    changed.Add(perfUpd);
                    log.Add(Tag + " repaired CanvasUpdateRegistry::PerformUpdate (" + fixedCatches + " catch handlers)");
                    n++;
                }
            }
        }

        // 5. UnityEngine.EventSystems.ExecuteEvents::{ValidateEventData<T>, Execute<T>}
        TypeDefinition ee = module.GetType("UnityEngine.EventSystems.ExecuteEvents");
        if (ee != null)
        {
            MethodDefinition valM = ee.Methods.FirstOrDefault(m => m.Name == "ValidateEventData" && m.HasGenericParameters && m.HasBody);
            if (valM != null)
            {
                GenericParameter tp = valM.GenericParameters[0];
                var argEx = new TypeReference("System", "ArgumentException", module, module.TypeSystem.CoreLibrary);
                var argExCtor = new MethodReference(".ctor", module.TypeSystem.Void, argEx) { HasThis = true };
                argExCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

                valM.Body = new MethodBody(valM) { InitLocals = true };
                var vCast = new VariableDefinition(module.TypeSystem.Object);
                valM.Body.Variables.Add(vCast);
                ILProcessor il = valM.Body.GetILProcessor();
                Instruction ok = il.Create(OpCodes.Ldloc, vCast);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Stloc, vCast);
                il.Emit(OpCodes.Ldloc, vCast);
                il.Emit(OpCodes.Brtrue, ok);
                il.Emit(OpCodes.Ldstr, "Invalid event data type");
                il.Emit(OpCodes.Newobj, argExCtor);
                il.Emit(OpCodes.Throw);
                il.Append(ok);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Ret);
                changed.Add(valM);
                log.Add(Tag + " repaired ExecuteEvents::ValidateEventData<T>");
                n++;
            }

            MethodDefinition execM = ee.Methods.FirstOrDefault(
                m => m.Name == "Execute" && m.HasGenericParameters && m.Parameters.Count == 3 && m.HasBody);
            MethodDefinition getEvList = ee.Methods.FirstOrDefault(
                m => m.Name == "GetEventList" && m.HasGenericParameters && m.Parameters.Count == 2);
            TypeDefinition handlerTd = module.GetType("UnityEngine.EventSystems.IEventSystemHandler");
            TypeDefinition listPoolTd = module.GetType("UnityEngine.UI.ListPool`1");
            if (execM != null && getEvList != null && handlerTd != null && listPoolTd != null)
            {
                GenericParameter tp = execM.GenericParameters[0];
                var lpInst = new GenericInstanceType(listPoolTd);
                lpInst.GenericArguments.Add(handlerTd);
                MethodDefinition lpGetDef = listPoolTd.Methods.First(m => m.Name == "Get");
                MethodDefinition lpRelDef = listPoolTd.Methods.First(m => m.Name == "Release");
                var lpGetRef = new MethodReference("Get", lpGetDef.ReturnType, lpInst) { HasThis = false };
                var lpRelRef = new MethodReference("Release", module.TypeSystem.Void, lpInst) { HasThis = false };
                lpRelRef.Parameters.Add(new ParameterDefinition(lpRelDef.Parameters[0].ParameterType));

                var listOpen = ((GenericInstanceType)lpGetDef.ReturnType).ElementType;
                if (!listOpen.HasGenericParameters)
                    listOpen.GenericParameters.Add(new GenericParameter("T", listOpen));
                var listInst = new GenericInstanceType(listOpen);
                listInst.GenericArguments.Add(handlerTd);
                var listCount = new MethodReference("get_Count", module.TypeSystem.Int32, listInst) { HasThis = true };
                var listGetItem = new MethodReference("get_Item", listOpen.GenericParameters[0], listInst) { HasThis = true };
                listGetItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                var getEvInst = new GenericInstanceMethod(getEvList);
                getEvInst.GenericArguments.Add(tp);

                var funcGit = (GenericInstanceType)execM.Parameters[2].ParameterType;
                TypeDefinition funcTd = funcGit.ElementType.Resolve();
                MethodDefinition funcInvDef = funcTd.Methods.First(m => m.Name == "Invoke");
                var funcInvRef = new MethodReference("Invoke", module.TypeSystem.Void, funcGit) { HasThis = true };
                foreach (var fp in funcInvDef.Parameters)
                    funcInvRef.Parameters.Add(new ParameterDefinition(fp.ParameterType));

                execM.Body = new MethodBody(execM) { InitLocals = true };
                var vList = new VariableDefinition(listInst);
                var vCount = new VariableDefinition(module.TypeSystem.Int32);
                var vI = new VariableDefinition(module.TypeSystem.Int32);
                var vH = new VariableDefinition(module.TypeSystem.Object);
                execM.Body.Variables.Add(vList);
                execM.Body.Variables.Add(vCount);
                execM.Body.Variables.Add(vI);
                execM.Body.Variables.Add(vH);

                ILProcessor il = execM.Body.GetILProcessor();
                Instruction loopBody = il.Create(OpCodes.Ldloc, vList);
                Instruction loopNext = il.Create(OpCodes.Ldloc, vI);
                Instruction loopCond = il.Create(OpCodes.Ldloc, vI);

                il.Emit(OpCodes.Call, lpGetRef);
                il.Emit(OpCodes.Stloc, vList);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Call, getEvInst);
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Callvirt, listCount);
                il.Emit(OpCodes.Stloc, vCount);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, vI);
                il.Emit(OpCodes.Br, loopCond);

                il.Append(loopBody);
                il.Emit(OpCodes.Ldloc, vI);
                il.Emit(OpCodes.Callvirt, listGetItem);
                il.Emit(OpCodes.Isinst, tp);
                il.Emit(OpCodes.Stloc, vH);
                il.Emit(OpCodes.Ldloc, vH);
                il.Emit(OpCodes.Brfalse, loopNext);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloc, vH);
                il.Emit(OpCodes.Unbox_Any, tp);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, funcInvRef);

                il.Append(loopNext);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vI);

                il.Append(loopCond);
                il.Emit(OpCodes.Ldloc, vCount);
                il.Emit(OpCodes.Blt, loopBody);

                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Call, lpRelRef);
                il.Emit(OpCodes.Ldloc, vCount);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Cgt);
                il.Emit(OpCodes.Ret);

                changed.Add(execM);
                log.Add(Tag + " repaired ExecuteEvents::Execute<T>");
                n++;
            }
        }

        return n;
    }

    static int RepairTmpXmlTagStackPush(ModuleDefinition module, ISet<MethodDefinition> changed,
                                        List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("TMPro.TMP_XmlTagStack`1");
        if (td == null) return 0;
        MethodDefinition push = td.Methods.FirstOrDefault(m => m.Name == "Push" && m.HasBody);
        FieldDefinition fStack = td.Fields.FirstOrDefault(f => f.Name == "itemStack");
        FieldDefinition fIndex = td.Fields.FirstOrDefault(f => f.Name == "index");
        FieldDefinition fCap = td.Fields.FirstOrDefault(f => f.Name == "m_capacity");
        if (push == null || fStack == null || fIndex == null || fCap == null) return 0;

        GenericParameter tp = td.GenericParameters[0];
        var selfInst = new GenericInstanceType(td);
        selfInst.GenericArguments.Add(tp);
        var stackRef = new FieldReference(fStack.Name, fStack.FieldType, selfInst);
        var indexRef = new FieldReference(fIndex.Name, fIndex.FieldType, selfInst);
        var capRef = new FieldReference(fCap.Name, fCap.FieldType, selfInst);

        var arrayType = new TypeReference("System", "Array", module, module.TypeSystem.CoreLibrary);
        var arrayCopy = new MethodReference("Copy", module.TypeSystem.Void, arrayType) { HasThis = false };
        arrayCopy.Parameters.Add(new ParameterDefinition(arrayType));
        arrayCopy.Parameters.Add(new ParameterDefinition(arrayType));
        arrayCopy.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        push.Body = new MethodBody(push) { InitLocals = true };
        var vOldCap = new VariableDefinition(module.TypeSystem.Int32);
        var vNext = new VariableDefinition(fStack.FieldType);
        push.Body.Variables.Add(vOldCap);
        push.Body.Variables.Add(vNext);
        ILProcessor il = push.Body.GetILProcessor();

        Instruction storeItem = il.Create(OpCodes.Ldarg_0);
        Instruction doubleCap = il.Create(OpCodes.Ldarg_0);
        Instruction allocArr = il.Create(OpCodes.Ldarg_0);
        Instruction assignArr = il.Create(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, indexRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, capRef);
        il.Emit(OpCodes.Bne_Un, storeItem);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, capRef);
        il.Emit(OpCodes.Stloc, vOldCap);
        il.Emit(OpCodes.Ldloc, vOldCap);
        il.Emit(OpCodes.Brtrue, doubleCap);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Stfld, capRef);
        il.Emit(OpCodes.Br, allocArr);

        il.Append(doubleCap);
        il.Emit(OpCodes.Ldloc, vOldCap);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stfld, capRef);

        il.Append(allocArr);
        il.Emit(OpCodes.Ldfld, capRef);
        il.Emit(OpCodes.Newarr, tp);
        il.Emit(OpCodes.Stloc, vNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, stackRef);
        il.Emit(OpCodes.Brfalse, assignArr);
        il.Emit(OpCodes.Ldloc, vOldCap);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, assignArr);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, stackRef);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Ldloc, vOldCap);
        il.Emit(OpCodes.Call, arrayCopy);

        il.Append(assignArr);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Stfld, stackRef);

        il.Append(storeItem);
        il.Emit(OpCodes.Ldfld, stackRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, indexRef);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stelem_Any, tp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, indexRef);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, indexRef);
        il.Emit(OpCodes.Ret);

        changed.Add(push);
        log.Add(Tag + " repaired TMPro.TMP_XmlTagStack`1::Push(T)");
        return 1;
    }

    static int RepairFileBasedPrefsGetSaveFile(ModuleDefinition module, ISet<MethodDefinition> changed,
                                               List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("FileBasedPrefs");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "GetSaveFile" && x.HasBody);
        if (m == null) return 0;

        MethodBody body = m.Body;
        ExceptionHandler eh = body.ExceptionHandlers.FirstOrDefault(
            h => h.HandlerType == ExceptionHandlerType.Catch && h.HandlerStart != null);
        if (eh == null) return 0;

        var insns = body.Instructions;
        int sIdx = insns.IndexOf(eh.HandlerStart);
        int eIdx = eh.HandlerEnd != null ? insns.IndexOf(eh.HandlerEnd) : insns.Count;
        if (sIdx < 0 || eIdx <= sIdx) return 0;

        int delIdx = -1;
        Instruction leaveTarget = null;
        for (int i = sIdx + 1; i < eIdx; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (mr != null && mr.Name == "DeleteAll")
            {
                delIdx = i;
                if (i + 1 < eIdx && (insns[i + 1].OpCode == OpCodes.Leave || insns[i + 1].OpCode == OpCodes.Leave_S))
                    leaveTarget = insns[i + 1].Operand as Instruction;
                break;
            }
        }
        if (delIdx < 0 || leaveTarget == null) return 0;

        Repairs.Cleanup.LongBranches(body);
        var delCall = (MethodReference)insns[delIdx].Operand;
        Instruction first = insns[sIdx];
        for (int i = sIdx + 1; i < eIdx; i++)
        {
            insns[i].OpCode = OpCodes.Nop;
            insns[i].Operand = null;
        }
        ILProcessor il = body.GetILProcessor();
        Instruction cur = first;
        Instruction[] seq = new[]
        {
            il.Create(OpCodes.Call, delCall),
            il.Create(OpCodes.Leave, leaveTarget),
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
        log.Add(Tag + " repaired FileBasedPrefs::GetSaveFile() catch handler");
        return 1;
    }

    static int RepairNoiseAndGrain(ModuleDefinition module, ISet<MethodDefinition> changed,
                                   List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("UnityStandardAssets.ImageEffects.NoiseAndGrain");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "DrawNoiseQuadGrid" && x.HasBody);
        if (m == null) return 0;

        MethodBody body = m.Body;
        var insns = body.Instructions;
        // Find UnityEngine.CoreModule scope from RenderTexture parameter
        IMetadataScope coreScope = m.Parameters[0].ParameterType.Scope;
        var rndType = new TypeReference("UnityEngine", "Random", module, coreScope);
        var rndRange = new MethodReference("Range", module.TypeSystem.Single, rndType) { HasThis = false };
        rndRange.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        rndRange.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var mathfType = new TypeReference("UnityEngine", "Mathf", module, coreScope);
        var mathfFloor = new MethodReference("Floor", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfFloor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        int hits = 0;
        Repairs.Cleanup.LongBranches(body);
        ILProcessor il = body.GetILProcessor();
        for (int i = 0; i + 6 < insns.Count; i++)
        {
            if (insns[i].OpCode != OpCodes.Ldstr || !((string)insns[i].Operand).Contains("0x180257770"))
                continue;
            // Pattern (7 insns):
            //   ldstr "__native_0x180257770((Random.Range(0f, 1f) * t2))"
            //   call __Rewind::Effect
            //   ldstr "__undefined()"
            //   call __Rewind::Opaque<int>
            //   call BitConverter::GetBytes
            //   ldc.i4.0
            //   call BitConverter::ToSingle
            var toSingle = insns[i + 6].Operand as MethodReference;
            if (toSingle == null || toSingle.Name != "ToSingle") continue;
            Instruction anchor = insns[i];
            for (int k = 1; k <= 6; k++)
            {
                insns[i + k].OpCode = OpCodes.Nop;
                insns[i + k].Operand = null;
            }
            anchor.OpCode = OpCodes.Ldc_R4;
            anchor.Operand = 0f;
            Instruction cur = anchor;
            Instruction[] seq = new[]
            {
                il.Create(OpCodes.Ldc_R4, 1f),
                il.Create(OpCodes.Call, rndRange),
                il.Create(OpCodes.Ldloc_2),
                il.Create(OpCodes.Mul),
                il.Create(OpCodes.Call, mathfFloor),
            };
            foreach (Instruction ins in seq)
            {
                il.InsertAfter(cur, ins);
                cur = ins;
            }
            hits++;
        }
        if (hits > 0)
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
            changed.Add(m);
            log.Add(Tag + " repaired NoiseAndGrain::DrawNoiseQuadGrid (" + hits + " floorf sites)");
        }
        return hits;
    }

    static int RepairHighlightChoiceSprite(ModuleDefinition module, ISet<MethodDefinition> changed,
                                           List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("HighlightChoiceSprite");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Update" && x.HasBody);
        FieldDefinition fDesel = td.Fields.FirstOrDefault(f => f.Name == "deselected");
        FieldDefinition fSel = td.Fields.FirstOrDefault(f => f.Name == "selected");
        FieldDefinition fClick = td.Fields.FirstOrDefault(f => f.Name == "clicked");
        FieldDefinition fInter = td.Fields.FirstOrDefault(f => f.Name == "inter");
        FieldDefinition fTmp = td.Fields.FirstOrDefault(f => f.Name == "TMP");
        FieldDefinition fTimer = td.Fields.FirstOrDefault(f => f.Name == "timer");
        FieldDefinition fState = td.Fields.FirstOrDefault(f => f.Name == "state");
        FieldDefinition fLastState = td.Fields.FirstOrDefault(f => f.Name == "lastState");
        FieldDefinition fDur = td.Fields.FirstOrDefault(f => f.Name == "duration");
        FieldDefinition fDeselDur = td.Fields.FirstOrDefault(f => f.Name == "deselectDuration");
        if (m == null || fDesel == null || fSel == null || fInter == null || fTmp == null ||
            fTimer == null || fState == null || fLastState == null || fDur == null || fDeselDur == null)
            return 0;

        MethodReference getCol = FindCall(m, "UnityEngine.Color UnityEngine.SpriteRenderer::get_color()");
        MethodReference setCol = FindCall(m, "System.Void UnityEngine.SpriteRenderer::set_color(UnityEngine.Color)");
        MethodReference colLerp = FindCall(m, "UnityEngine.Color UnityEngine.Color::Lerp(UnityEngine.Color,UnityEngine.Color,System.Single)");
        TypeDefinition interTd = module.GetType("Interaction");
        FieldDefinition fInRange = interTd != null ? interTd.Fields.FirstOrDefault(f => f.Name == "inRange") : null;
        TypeDefinition rTimeTd = module.GetType("rTime");
        FieldDefinition fDt = rTimeTd != null ? rTimeTd.Fields.FirstOrDefault(f => f.Name == "deltaTime") : null;
        if (getCol == null || setCol == null || colLerp == null || fInRange == null || fDt == null) return 0;

        // Clean implementation without Rewind __frame() Color-by-ptr gaps:
        // int nextState = inter.inRange ? 1 : 0;
        // float dur = (nextState == 1) ? duration : deselectDuration;
        // timer = (lastState == nextState) ? timer + (dur > 0 ? rTime.deltaTime / dur : 1f) : 0f;
        // state = nextState; lastState = nextState;
        // TMP.color = Color.Lerp(TMP.color, nextState == 1 ? selected : deselected, timer);
        m.Body = new MethodBody(m) { InitLocals = true };
        var vNext = new VariableDefinition(module.TypeSystem.Int32);
        var vDur = new VariableDefinition(module.TypeSystem.Single);
        var vTarget = new VariableDefinition(fSel.FieldType);
        m.Body.Variables.Add(vNext);
        m.Body.Variables.Add(vDur);
        m.Body.Variables.Add(vTarget);
        ILProcessor il = m.Body.GetILProcessor();

        Instruction done = il.Create(OpCodes.Ret);
        Instruction isSelected = il.Create(OpCodes.Ldc_I4_1);
        Instruction afterRange = il.Create(OpCodes.Ldarg_0);
        Instruction resetTimer = il.Create(OpCodes.Ldarg_0);
        Instruction doLerp = il.Create(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInter);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTmp);
        il.Emit(OpCodes.Brfalse, done);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInter);
        il.Emit(OpCodes.Ldfld, fInRange);
        il.Emit(OpCodes.Brtrue, isSelected);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fDeselDur);
        il.Emit(OpCodes.Stloc, vDur);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fDesel);
        il.Emit(OpCodes.Stloc, vTarget);
        il.Emit(OpCodes.Br, afterRange);

        il.Append(isSelected);
        il.Emit(OpCodes.Stloc, vNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fDur);
        il.Emit(OpCodes.Stloc, vDur);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSel);
        il.Emit(OpCodes.Stloc, vTarget);

        il.Append(afterRange);
        il.Emit(OpCodes.Ldfld, fLastState);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Bne_Un, resetTimer);
        il.Emit(OpCodes.Ldloc, vDur);
        il.Emit(OpCodes.Ldc_R4, 0.0001f);
        il.Emit(OpCodes.Ble_Un, doLerp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTimer);
        il.Emit(OpCodes.Ldsfld, fDt);
        il.Emit(OpCodes.Ldloc, vDur);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, fTimer);
        il.Emit(OpCodes.Br, doLerp);

        il.Append(resetTimer);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stfld, fTimer);

        il.Append(doLerp);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Stfld, fState);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Stfld, fLastState);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTmp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTmp);
        il.Emit(OpCodes.Callvirt, getCol);
        il.Emit(OpCodes.Ldloc, vTarget);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTimer);
        il.Emit(OpCodes.Call, colLerp);
        il.Emit(OpCodes.Callvirt, setCol);
        il.Append(done);

        changed.Add(m);
        log.Add(Tag + " repaired HighlightChoiceSprite::Update()");
        return 1;
    }

    static int RepairHighlightChoice(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("HighlightChoice");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Update" && x.HasBody);
        FieldDefinition fDesel = td.Fields.FirstOrDefault(f => f.Name == "deselected");
        FieldDefinition fSel = td.Fields.FirstOrDefault(f => f.Name == "selected");
        FieldDefinition fInter = td.Fields.FirstOrDefault(f => f.Name == "inter");
        FieldDefinition fTmp = td.Fields.FirstOrDefault(f => f.Name == "TMP");
        FieldDefinition fTimer = td.Fields.FirstOrDefault(f => f.Name == "timer");
        FieldDefinition fState = td.Fields.FirstOrDefault(f => f.Name == "state");
        FieldDefinition fLastState = td.Fields.FirstOrDefault(f => f.Name == "lastState");
        FieldDefinition fDur = td.Fields.FirstOrDefault(f => f.Name == "duration");
        FieldDefinition fDeselDur = td.Fields.FirstOrDefault(f => f.Name == "deselectDuration");
        if (m == null || fDesel == null || fSel == null || fInter == null || fTmp == null ||
            fTimer == null || fState == null || fLastState == null || fDur == null || fDeselDur == null)
            return 0;

        MethodReference getCol = FindCall(m, "UnityEngine.Color UnityEngine.UI.Graphic::get_color()");
        MethodReference setCol = FindCall(m, "System.Void UnityEngine.UI.Graphic::set_color(UnityEngine.Color)");
        MethodReference colLerp = FindCall(m, "UnityEngine.Color UnityEngine.Color::Lerp(UnityEngine.Color,UnityEngine.Color,System.Single)");
        TypeDefinition interTd = module.GetType("Interaction");
        FieldDefinition fInRange = interTd != null ? interTd.Fields.FirstOrDefault(f => f.Name == "inRange") : null;
        TypeDefinition rTimeTd = module.GetType("rTime");
        FieldDefinition fDt = rTimeTd != null ? rTimeTd.Fields.FirstOrDefault(f => f.Name == "deltaTime") : null;
        if (getCol == null || setCol == null || colLerp == null || fInRange == null || fDt == null) return 0;

        m.Body = new MethodBody(m) { InitLocals = true };
        var vNext = new VariableDefinition(module.TypeSystem.Int32);
        var vDur = new VariableDefinition(module.TypeSystem.Single);
        var vTarget = new VariableDefinition(fSel.FieldType);
        m.Body.Variables.Add(vNext);
        m.Body.Variables.Add(vDur);
        m.Body.Variables.Add(vTarget);
        ILProcessor il = m.Body.GetILProcessor();

        Instruction done = il.Create(OpCodes.Ret);
        Instruction isSelected = il.Create(OpCodes.Ldc_I4_1);
        Instruction afterRange = il.Create(OpCodes.Ldarg_0);
        Instruction resetTimer = il.Create(OpCodes.Ldarg_0);
        Instruction doLerp = il.Create(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInter);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTmp);
        il.Emit(OpCodes.Brfalse, done);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fInter);
        il.Emit(OpCodes.Ldfld, fInRange);
        il.Emit(OpCodes.Brtrue, isSelected);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fDeselDur);
        il.Emit(OpCodes.Stloc, vDur);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fDesel);
        il.Emit(OpCodes.Stloc, vTarget);
        il.Emit(OpCodes.Br, afterRange);

        il.Append(isSelected);
        il.Emit(OpCodes.Stloc, vNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fDur);
        il.Emit(OpCodes.Stloc, vDur);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSel);
        il.Emit(OpCodes.Stloc, vTarget);

        il.Append(afterRange);
        il.Emit(OpCodes.Ldfld, fLastState);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Bne_Un, resetTimer);
        il.Emit(OpCodes.Ldloc, vDur);
        il.Emit(OpCodes.Ldc_R4, 0.0001f);
        il.Emit(OpCodes.Ble_Un, doLerp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTimer);
        il.Emit(OpCodes.Ldsfld, fDt);
        il.Emit(OpCodes.Ldloc, vDur);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, fTimer);
        il.Emit(OpCodes.Br, doLerp);

        il.Append(resetTimer);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stfld, fTimer);

        il.Append(doLerp);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Stfld, fState);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vNext);
        il.Emit(OpCodes.Stfld, fLastState);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTmp);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTmp);
        il.Emit(OpCodes.Callvirt, getCol);
        il.Emit(OpCodes.Ldloc, vTarget);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fTimer);
        il.Emit(OpCodes.Call, colLerp);
        il.Emit(OpCodes.Callvirt, setCol);
        il.Append(done);

        changed.Add(m);
        log.Add(Tag + " repaired HighlightChoice::Update()");
        return 1;
    }

    static int RepairOptionsMenu(ModuleDefinition module, ISet<MethodDefinition> changed,
                                 List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("OptionsMenu");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "LinearToDecibel" && x.HasBody);
        if (m == null) return 0;

        AssemblyNameReference coreAsm = module.AssemblyReferences.FirstOrDefault(r => r.Name == "UnityEngine.CoreModule");
        if (coreAsm == null) return 0;
        var mathfType = new TypeReference("UnityEngine", "Mathf", module, coreAsm);
        var log10 = new MethodReference("Log10", module.TypeSystem.Single, mathfType) { HasThis = false };
        log10.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        m.Body = new MethodBody(m) { InitLocals = true };
        ILProcessor il = m.Body.GetILProcessor();
        Instruction nonZero = il.Create(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Bgt_Un, nonZero);
        il.Emit(OpCodes.Ldc_R4, -144f);
        il.Emit(OpCodes.Ret);
        il.Append(nonZero);
        il.Emit(OpCodes.Call, log10);
        il.Emit(OpCodes.Ldc_R4, 20f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired OptionsMenu::LinearToDecibel(float)");
        return 1;
    }

    static int RepairSaveSystemWorkerBase(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        TypeDefinition sw = module.GetType("PlatformManagement.SaveSystemWorkerBase");
        TypeDefinition inode = module.GetType("PlatformManagement.Nodes.INode");
        if (sw == null || inode == null) return 0;

        TypeDefinition fileDataTd = sw.NestedTypes.FirstOrDefault(t => t.Name == "FileData");
        FieldDefinition fData = fileDataTd != null ? fileDataTd.Fields.FirstOrDefault(f => f.Name == "data") : null;
        MethodDefinition inodeTryGet = inode.Methods.FirstOrDefault(m => m.Name == "TryGetData" && m.HasGenericParameters);
        MethodDefinition inodeGetPath = inode.Methods.FirstOrDefault(m => m.Name == "GetPathSkipRoot");
        if (fileDataTd == null || fData == null || inodeTryGet == null || inodeGetPath == null) return 0;

        int n = 0;

        // 1. FileReadBytes(string): replace __InterfaceInvokeDataSlow/0x1802392F0 with INode.TryGetData<FileData>(out fd)
        MethodDefinition frb = sw.Methods.FirstOrDefault(m => m.Name == "FileReadBytes" && m.HasBody);
        if (frb != null)
        {
            MethodBody body = frb.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            int startIdx = -1, failIdx = -1, retIdx = -1;
            for (int i = 0; i < insns.Count; i++)
            {
                if (startIdx < 0 && insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__undefined()")
                    startIdx = i;
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("does not have data of type FileData"))
                    failIdx = i - 2;
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Reference")
                    retIdx = i;
            }
            if (startIdx > 0 && failIdx > startIdx && retIdx > failIdx)
            {
                var vFd = new VariableDefinition(fileDataTd);
                body.Variables.Add(vFd);
                var tryGetFd = new GenericInstanceMethod(inodeTryGet);
                tryGetFd.GenericArguments.Add(fileDataTd);

                Instruction anchor = insns[startIdx];
                Instruction failLabel = insns[failIdx];
                // Nop [startIdx .. failIdx - 1] and the dead [failIdx+5 .. retIdx]
                for (int i = startIdx; i < failIdx; i++) { insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null; }
                for (int i = retIdx - 2; i <= retIdx + 1 && i < insns.Count; i++) { insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null; }
                // Also nop the IL_0124 __klass() block between fail br.s and IL_0132
                for (int i = failIdx; i < retIdx; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__klass()")
                    {
                        for (int j = i; j < retIdx && j <= i + 4; j++) { insns[j].OpCode = OpCodes.Nop; insns[j].Operand = null; }
                        break;
                    }
                }

                ILProcessor il = body.GetILProcessor();
                Instruction cur = anchor;
                foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Ldloc, body.Variables[6]),
                    il.Create(OpCodes.Ldloca, vFd),
                    il.Create(OpCodes.Callvirt, tryGetFd),
                    il.Create(OpCodes.Brfalse, failLabel),
                    il.Create(OpCodes.Ldloca, vFd),
                    il.Create(OpCodes.Ldfld, fData),
                    il.Create(OpCodes.Ret),
                })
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
                changed.Add(frb);
                n++;
            }
        }

        // 2. FileWriteBytes / FileDelete / DirectoryDelete: replace __InterfaceInvoker() + Reference<string> with node.GetPathSkipRoot()
        foreach (var spec in new[] { Tuple.Create("FileWriteBytes", 2), Tuple.Create("FileDelete", 1), Tuple.Create("DirectoryDelete", 1) })
        {
            MethodDefinition m = sw.Methods.FirstOrDefault(x => x.Name == spec.Item1 && x.HasBody);
            if (m == null) continue;
            MethodBody body = m.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();

            var vPath = new VariableDefinition(module.TypeSystem.String);
            bool patched = false;
            for (int i = 0; i + 2 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__InterfaceInvoker()")
                {
                    body.Variables.Add(vPath);
                    Instruction anchor = insns[i];
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    insns[i + 2].OpCode = OpCodes.Nop; insns[i + 2].Operand = null;
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, body.Variables[spec.Item2]),
                        il.Create(OpCodes.Callvirt, inodeGetPath),
                        il.Create(OpCodes.Stloc, vPath),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    patched = true;
                    break;
                }
            }
            if (!patched) continue;
            for (int i = 1; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Reference")
                {
                    insns[i - 1].OpCode = OpCodes.Ldloc;
                    insns[i - 1].Operand = vPath;
                    insns[i].OpCode = OpCodes.Nop;
                    insns[i].Operand = null;
                }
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
            n++;
        }

        if (n > 0) log.Add(Tag + " repaired PlatformManagement.SaveSystemWorkerBase (" + n + " methods)");
        return n;
    }

    static int RepairBootScreenIntro(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("BootScreenIntro");
        if (td == null) return 0;
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "Update" && x.HasBody);
        FieldDefinition fSkipTimer = td.Fields.FirstOrDefault(f => f.Name == "skipTimer");
        if (m == null || fSkipTimer == null) return 0;

        AssemblyNameReference coreAsm = module.AssemblyReferences.FirstOrDefault(r => r.Name == "UnityEngine.CoreModule");
        if (coreAsm == null) return 0;
        var mathfType = new TypeReference("UnityEngine", "Mathf", module, coreAsm);
        var mathfSin = new MethodReference("Sin", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfSin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        MethodBody body = m.Body;
        Repairs.Cleanup.LongBranches(body);
        var insns = body.Instructions;
        ILProcessor il = body.GetILProcessor();

        for (int i = 0; i + 9 < insns.Count; i++)
        {
            if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__native_0x180256030"))
            {
                // Nop 0x180256030 Effect, then find __undefined() + BitConverter::ToSingle right after and replace with Mathf.Sin(skipTimer * 5f)
                insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                for (int j = i + 2; j < Math.Min(insns.Count - 4, i + 12); j++)
                {
                    if (insns[j].OpCode == OpCodes.Ldstr && (string)insns[j].Operand == "__undefined()")
                    {
                        Instruction anchor = insns[j];
                        for (int k = 0; k <= 4; k++) { insns[j + k].OpCode = OpCodes.Nop; insns[j + k].Operand = null; }
                        Instruction cur = anchor;
                        foreach (Instruction ins in new[]
                        {
                            il.Create(OpCodes.Ldarg_0),
                            il.Create(OpCodes.Ldfld, fSkipTimer),
                            il.Create(OpCodes.Ldc_R4, 5f),
                            il.Create(OpCodes.Mul),
                            il.Create(OpCodes.Call, mathfSin),
                        })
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
                        log.Add(Tag + " repaired BootScreenIntro::Update() (Mathf.Sin)");
                        return 1;
                    }
                }
                break;
            }
        }
        return 0;
    }

    static int RepairInputGlyphs(ModuleDefinition module, ISet<MethodDefinition> changed,
                                 List<string> log, List<string> errors)
    {
        TypeDefinition ig = module.GetType("InputGlyphs");
        if (ig == null) return 0;

        var str2d = new ArrayType(module.TypeSystem.String, 2);
        var str2dCtor = new MethodReference(".ctor", module.TypeSystem.Void, str2d) { HasThis = true };
        str2dCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        str2dCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var str2dGet = new MethodReference("Get", module.TypeSystem.String, str2d) { HasThis = true };
        str2dGet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        str2dGet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var str2dSet = new MethodReference("Set", module.TypeSystem.Void, str2d) { HasThis = true };
        str2dSet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        str2dSet.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        str2dSet.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        int n = 0;

        // 1. InputGlyphs::.cctor(): replace every 0x1802390D0 + 2x __store8 + Reference<string[,]> with new string[1, 2]
        MethodDefinition cctor = ig.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic && m.HasBody);
        if (cctor != null)
        {
            MethodBody body = cctor.Body;
            Repairs.Cleanup.LongBranches(body);
            var vArr = new VariableDefinition(str2d);
            body.Variables.Add(vArr);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();

            Func<string, string> extractQuoted = s =>
            {
                int q1 = s.IndexOf('"');
                int q2 = s.LastIndexOf('"');
                if (q1 >= 0 && q2 > q1) return s.Substring(q1 + 1, q2 - q1 - 1);
                return "";
            };

            int blocks = 0;
            for (int i = 0; i + 10 < insns.Count; i++)
            {
                if (insns[i].OpCode != OpCodes.Ldstr || !((string)insns[i].Operand).Contains("0x1802390D0"))
                    continue;
                // Find the two __store8 effects (+ 32L and + 40L) and the Reference<string[,]> call
                string s0 = "", s1 = "";
                int refIdx = -1;
                for (int j = i + 1; j < Math.Min(insns.Count, i + 14); j++)
                {
                    if (insns[j].OpCode == OpCodes.Ldstr && insns[j].Operand is string)
                    {
                        string st = (string)insns[j].Operand;
                        if (st.Contains("+ 32L")) s0 = extractQuoted(st);
                        else if (st.Contains("+ 40L")) s1 = extractQuoted(st);
                    }
                    var mr = insns[j].Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Reference")
                    {
                        refIdx = j;
                        break;
                    }
                }
                if (refIdx < i + 6) continue;

                // Keep `ldloc.0; ldc.i4 <key>` right before `ldloc Vx; call Reference`!
                // Pattern before refIdx: [i..i+6] = alloc + 2 stores; [i+7..refIdx-2] = ldloc.0; ldc.i4 <key>; [refIdx-1..refIdx] = ldloc Vx; Reference
                int afterStores = i + 1;
                for (int j = i + 1; j < refIdx; j++)
                {
                    var mr = insns[j].Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "__Rewind" && mr.Name == "Effect")
                        afterStores = j + 1;
                }
                Instruction anchor = insns[i];
                for (int j = i; j < afterStores; j++) { insns[j].OpCode = OpCodes.Nop; insns[j].Operand = null; }
                insns[refIdx - 1].OpCode = OpCodes.Ldloc;
                insns[refIdx - 1].Operand = vArr;
                insns[refIdx].OpCode = OpCodes.Nop;
                insns[refIdx].Operand = null;

                Instruction cur = anchor;
                foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Ldc_I4_1),
                    il.Create(OpCodes.Ldc_I4_2),
                    il.Create(OpCodes.Newobj, str2dCtor),
                    il.Create(OpCodes.Stloc, vArr),
                    il.Create(OpCodes.Ldloc, vArr),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldstr, s0),
                    il.Create(OpCodes.Call, str2dSet),
                    il.Create(OpCodes.Ldloc, vArr),
                    il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldc_I4_1),
                    il.Create(OpCodes.Ldstr, s1),
                    il.Create(OpCodes.Call, str2dSet),
                })
                {
                    il.InsertAfter(cur, ins);
                    cur = ins;
                }
                blocks++;
            }
            if (blocks > 0)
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
                changed.Add(cctor);
                n++;
            }
        }

        // 2. getGlyphForActionRewired, getGlyphForActionDefaults, getGlyphForButtonRewired:
        // Replace `+ 40L` with `arrVar.Get(0, 1)` and `+ 32L` with `arrVar.Get(0, 0)`.
        foreach (string mName in new[] { "getGlyphForActionRewired", "getGlyphForActionDefaults", "getGlyphForButtonRewired" })
        {
            MethodDefinition gm = ig.Methods.FirstOrDefault(m => m.Name == mName && m.HasBody);
            if (gm == null) continue;
            MethodBody body = gm.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();

            VariableDefinition lastArrVar = null;
            int hits = 0;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                // Track most recently stored string[,] local
                VariableDefinition sv = null;
                if (insns[i].OpCode == OpCodes.Stloc_0) sv = body.Variables[0];
                else if (insns[i].OpCode == OpCodes.Stloc_1) sv = body.Variables[1];
                else if (insns[i].OpCode == OpCodes.Stloc_2) sv = body.Variables[2];
                else if (insns[i].OpCode == OpCodes.Stloc_3) sv = body.Variables[3];
                else if (insns[i].OpCode == OpCodes.Stloc || insns[i].OpCode == OpCodes.Stloc_S) sv = insns[i].Operand as VariableDefinition;
                if (sv != null && sv.VariableType.FullName == "System.String[,]")
                    lastArrVar = sv;

                if (insns[i].OpCode == OpCodes.Ldstr && insns[i].Operand is string && lastArrVar != null)
                {
                    string st = (string)insns[i].Operand;
                    int col = st.Contains("+ 40L") ? 1 : (st.Contains("+ 32L") ? 0 : -1);
                    if (col < 0) continue;
                    Instruction anchor = insns[i];
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, lastArrVar),
                        il.Create(OpCodes.Ldc_I4_0),
                        il.Create(col == 1 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
                        il.Create(OpCodes.Call, str2dGet),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    hits++;
                }
            }
            if (hits > 0)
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
                changed.Add(gm);
                n++;
            }
        }

        if (n > 0) log.Add(Tag + " repaired InputGlyphs (.cctor + getGlyph* 2D arrays, " + n + " methods)");
        return n;
    }

    static T UniqueOrNull<T>(IEnumerable<T> items, Func<T, bool> match) where T : class
    {
        var matches = items.Where(match).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    static MethodDefinition FindBody(TypeDefinition type, string name, string owner, List<string> errors)
    {
        var method = type == null ? null : UniqueOrNull(type.Methods, m => m.Name == name);
        if (method != null && method.HasBody) return method;
        errors.Add(Tag + ": expected one method with a body for " + owner + "." + name);
        return null;
    }

    // Rewind separates a native call (Effect) from the float it produced
    // (Opaque -> GetBytes -> ToSingle). Keep the intervening stack operations,
    // including the 360 on the negative-x path in Vector25.Angle.
    static int RepairNativeFloats(MethodDefinition method, string[] natives, int results,
                                  Func<int, Instruction[]> emit, ISet<MethodDefinition> changed,
                                  List<string> errors)
    {
        if (method == null || !method.HasBody)
        {
            errors.Add(Tag + ": missing native float method body for " + (method == null ? natives[0] : method.FullName));
            return 0;
        }
        var body = method.Body;
        var code = body.Instructions;
        var effects = new List<int>();
        var values = new List<int>();
        for (int i = 1; i < code.Count; ++i)
        {
            var call = code[i].Operand as MethodReference;
            if (call == null || call.DeclaringType.FullName != "__Rewind") continue;
            string text = code[i - 1].Operand as string;
            if (call.Name == "Effect" && effects.Count < natives.Length && text != null &&
                text.StartsWith("__native_" + natives[effects.Count] + "(", StringComparison.Ordinal))
                effects.Add(i - 1);
            else if (call.Name == "Opaque" && text == "__undefined()" && i + 3 < code.Count &&
                     Convert.ToString(code[i + 1].Operand) == "System.Byte[] System.BitConverter::GetBytes(System.Int32)" &&
                     code[i + 2].OpCode == OpCodes.Ldc_I4_0 &&
                     Convert.ToString(code[i + 3].Operand) == "System.Single System.BitConverter::ToSingle(System.Byte[],System.Int32)")
                values.Add(i - 1);
            else if (call.Name != "Note")
            {
                errors.Add(Tag + ": unexpected Rewind call in " + method.FullName);
                return 0;
            }
        }
        if (effects.Count != natives.Length || values.Count != results)
        {
            errors.Add(Tag + ": unexpected native float sites in " + method.FullName);
            return 0;
        }

        Repairs.Cleanup.LongBranches(body);
        ILProcessor il = body.GetILProcessor();
        foreach (int start in effects) ClearInstructions(body, start, 2);
        // PlayerAim lost the store as well as the result. Restore it at the call.
        var sites = results == 0 ? effects : values;
        for (int i = sites.Count - 1; i >= 0; --i)
        {
            if (results != 0) ClearInstructions(body, sites[i], 5);
            Instruction cursor = code[sites[i]];
            foreach (Instruction ins in emit(i))
            {
                il.InsertAfter(cursor, ins);
                cursor = ins;
            }
        }
        ClearRewindNote(body);
        changed.Add(method);
        return 1;
    }

    static void ClearInstructions(MethodBody body, int start, int count)
    {
        for (int i = start; i < start + count; ++i)
        {
            body.Instructions[i].OpCode = OpCodes.Nop;
            body.Instructions[i].Operand = null;
        }
    }

    static void ClearRewindNote(MethodBody body)
    {
        var code = body.Instructions;
        if (code.Count < 2 || code[0].OpCode != OpCodes.Ldstr) return;
        var call = code[1].Operand as MethodReference;
        if (call != null && call.DeclaringType.FullName == "__Rewind" && call.Name == "Note")
            ClearInstructions(body, 0, 2);
    }

    static bool IsLocalStore(Instruction ins)
    {
        return ins.OpCode == OpCodes.Stloc || ins.OpCode == OpCodes.Stloc_S;
    }

    static bool IsFrameCall(Instruction ins)
    {
        return ins.OpCode == OpCodes.Call &&
            Convert.ToString(ins.Operand) == "T __Rewind::Opaque<System.Int64>(System.String)";
    }

    // Three targeting branches converge on Distance(target.position, muzzle.position).
    // Rewind treated the addresses of the two x64 struct temporaries as Int64s.
    static int RepairAimDistances(MethodDefinition method, TypeReference vector, ISet<MethodDefinition> changed,
                                  List<string> errors)
    {
        if (method == null || !method.HasBody || method.Body.Variables.Count <= 5)
        {
            errors.Add(Tag + ": expected PlayerAim.NonAllocSphere body with position locals");
            return 0;
        }
        var body = method.Body;
        var code = body.Instructions;
        var frames = code.Where(ins => ins.OpCode == OpCodes.Ldstr && ins.Operand as string == "__frame()").ToArray();
        var target = body.Variables[4];
        var muzzle = body.Variables[5];
        if (frames.Length != 6 || target.VariableType.MetadataType != MetadataType.Int64 ||
            muzzle.VariableType.MetadataType != MetadataType.Int64)
        {
            errors.Add(Tag + ": unexpected position locals in " + method.FullName);
            return 0;
        }
        // Validate every branch before changing the shared locals or any instructions.
        var starts = new int[3];
        for (int pair = 0; pair < starts.Length; ++pair)
        {
            int start = starts[pair] = code.IndexOf(frames[2 * pair]);
            if (start < 6 || start + 5 >= code.Count ||
                !IsFrameCall(code[start + 1]) || !IsLocalStore(code[start + 2]) ||
                code[start + 2].Operand != target || code[start + 3] != frames[2 * pair + 1] ||
                !IsFrameCall(code[start + 4]) || !IsLocalStore(code[start + 5]) || code[start + 5].Operand != muzzle)
            {
                errors.Add(Tag + ": unexpected distance arguments in " + method.FullName);
                return 0;
            }
            if (pair < 2)
            {
                // Preserve the values returned by the two Transform getters.
                foreach (int offset in new[] { -4, -1 })
                {
                    var getter = code[start + offset - 1].Operand as MethodReference;
                    var pop = code[start + offset];
                    if (code[start + offset - 1].OpCode != OpCodes.Callvirt || getter == null ||
                        getter.FullName != "UnityEngine.Vector3 UnityEngine.Transform::get_position()" ||
                        pop.OpCode != OpCodes.Pop)
                    {
                        errors.Add(Tag + ": expected discarded position in " + method.FullName);
                        return 0;
                    }
                }
            }
            else
            {
                // The last branch already materialized both vectors in locals.
                var t = code[start - 1].Operand as VariableDefinition;
                var m = code[start - 6].Operand as VariableDefinition;
                if (!IsLocalStore(code[start - 1]) || !IsLocalStore(code[start - 6]) ||
                    t == null || m == null || t.VariableType.FullName != vector.FullName || m.VariableType.FullName != vector.FullName)
                {
                    errors.Add(Tag + ": expected saved positions in " + method.FullName);
                    return 0;
                }
            }
        }
        foreach (int start in starts.Take(2))
        {
            code[start - 4].OpCode = code[start - 1].OpCode = OpCodes.Stloc;
            code[start - 4].Operand = target;
            code[start - 1].Operand = muzzle;
            ClearInstructions(body, start, 6);
        }
        foreach (int offset in new[] { 0, 3 })
        {
            int site = starts[2] + offset;
            ClearInstructions(body, site, 2);
            code[site].OpCode = OpCodes.Ldloc;
            code[site].Operand = code[starts[2] - (offset == 0 ? 1 : 6)].Operand;
        }
        target.VariableType = muzzle.VariableType = vector;
        Repairs.Cleanup.LongBranches(body);
        ClearRewindNote(body);
        changed.Add(method);
        return 1;
    }

    // Rewind inferred stack addresses for three RGBA values at the shared cursor
    // setter, and emitted two 16-byte Rect writes into a 12-byte Vector3.
    static int RepairInteractionIcon(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> errors)
    {
        var type = module.GetType("InteractionTypeIcon");
        var update = type == null ? null : type.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody);
        var clear = type == null ? null : type.Fields.SingleOrDefault(f => f.Name == "clear" && f.FieldType.FullName == "UnityEngine.Color");
        if (update == null || clear == null || update.Body.Variables.Count < 48)
        {
            errors.Add(Tag + ": missing InteractionTypeIcon color state");
            return 0;
        }
        var body = update.Body;
        var code = body.Instructions;
        var vars = body.Variables;
        var sites = code.Where(i => i.OpCode == OpCodes.Ldstr && i.Operand as string == "__frame()")
                        .Select(i => code.IndexOf(i)).ToArray();
        var rects = code.Where(i => i.OpCode == OpCodes.Call &&
            Convert.ToString(i.Operand) == "System.Void UnityEngine.Rect::.ctor(System.Single,System.Single,System.Single,System.Single)")
                        .Select(i => code.IndexOf(i)).ToArray();
        if (sites.Length != 3 || sites.Any(i => i < 4 || i + 3 >= code.Count || !IsFrameCall(code[i + 1]) ||
            !IsLocalStore(code[i + 2]) || code[i + 2].Operand != vars[i == sites[1] ? 33 : 31]) ||
            sites[2] + 11 >= code.Count || code[sites[0] + 3].Operand != code[sites[2] + 3] ||
            code[sites[1] + 3].Operand != code[sites[2] + 8] || code[sites[1] - 3].Operand != vars[42] ||
            code[sites[2] + 10].Operand != vars[33] ||
            Convert.ToString(code[sites[2] + 11].Operand) != "System.Void UnityEngine.UI.Graphic::set_color(UnityEngine.Color)" ||
            vars[42].VariableType.FullName != "UnityEngine.Color" ||
            vars[31].VariableType.MetadataType != MetadataType.Int64 || vars[33].VariableType.MetadataType != MetadataType.Int64 ||
            rects.Length != 2 || rects.Any(i => i < 5 || i + 8 >= code.Count || code[i - 5].Operand != vars[44] ||
                code[i - 5].OpCode != OpCodes.Ldloca_S || code[i + 8].OpCode != OpCodes.Newobj ||
                Convert.ToString(code[i + 8].Operand) != "System.Void UnityEngine.Color::.ctor(System.Single,System.Single,System.Single,System.Single)"))
        {
            errors.Add(Tag + ": unexpected InteractionTypeIcon.Update color flow");
            return 0;
        }

        // The reverse and no-crosshair branches hide icon and dot respectively.
        // The fade path has already computed dot.color in its typed temporary.
        vars[31].VariableType = vars[33].VariableType = clear.FieldType;
        foreach (int i in new[] { sites[0], sites[2] })
        {
            code[i].OpCode = OpCodes.Ldarg_0;
            code[i].Operand = null;
            code[i + 1].OpCode = OpCodes.Ldfld;
            code[i + 1].Operand = clear;
        }
        code[sites[1]].OpCode = OpCodes.Ldloc;
        code[sites[1]].Operand = vars[42];
        ClearInstructions(body, sites[1] + 1, 1);
        foreach (int i in rects)
        {
            // Feed the four existing float operands directly to the existing Color constructor.
            ClearInstructions(body, i - 5, 1);
            ClearInstructions(body, i, 8);
        }
        // The same inference reduced both the target and result of the six
        // Event UI color fades to RGB, forcing every prompt's alpha to zero.
        var fades = code.Where(i => i.OpCode == OpCodes.Call && Convert.ToString(i.Operand) ==
            "UnityEngine.Color UnityEngine.Color::Lerp(UnityEngine.Color,UnityEngine.Color,System.Single)")
            .Select(i => code.IndexOf(i)).Where(i => i > 2 && code[i - 2].Operand == vars[44]).ToArray();
        if (fades.Length != 6 || fades.Any(i => i < 36 || i + 12 >= code.Count ||
                code[i - 3].Operand != vars[42] || code[i + 1].Operand != vars[47] ||
                code[i + 9].Operand != vars[44] || code[i + 11].Operand != vars[44] ||
                Convert.ToString(code[i + 12].Operand) != "System.Void UnityEngine.UI.Graphic::set_color(UnityEngine.Color)") ||
            fades.Take(3).Any(i => code[i - 10].Operand != vars[44]) ||
            fades.Skip(3).Any(i => code[i - 30].Operand != vars[44] ||
                code[i - 36].OpCode != OpCodes.Ldloc_S || code[i - 10].OpCode != OpCodes.Shr_Un ||
                Convert.ToString(code[i - 8].Operand) != "System.Byte[] System.BitConverter::GetBytes(System.Int32)" ||
                Convert.ToString(code[i - 6].Operand) != "System.Single System.BitConverter::ToSingle(System.Byte[],System.Int32)"))
        {
            errors.Add(Tag + ": unexpected InteractionTypeIcon.Update prompt fade");
            return 0;
        }

        var targetColor = new VariableDefinition(clear.FieldType);
        body.Variables.Add(targetColor);
        var il = body.GetILProcessor();
        for (int f = fades.Length - 1; f >= 0; --f)
        {
            int i = fades[f];
            // Use the unmodified Color returned by Lerp when calling set_color.
            ClearInstructions(body, i + 2, 8);
            code[i + 11].Operand = vars[47];
            code[i - 2].OpCode = OpCodes.Ldloc;
            code[i - 2].Operand = targetColor;
            int store = i - (f < 3 ? 10 : 30);
            code[store].OpCode = OpCodes.Stloc;
            code[store].Operand = targetColor;
            if (f < 3)
            {
                // These prompts always fade to the serialized clear color.
                ClearInstructions(body, store - 4, 4);
                code[store - 2].OpCode = OpCodes.Ldarg_0;
                code[store - 1].OpCode = OpCodes.Ldfld;
                code[store - 1].Operand = clear;
                continue;
            }
            // Other branches already selected clear or white. The low 32 bits
            // of the final packed pair contain blue, the high 32 contain alpha.
            // Mirror the decoder used by the source color immediately below.
            var ctor = code[store - 1];
            ctor.Operand = code[i - 5].Operand;
            var pair = (VariableDefinition)code[i - 36].Operand;
            var getBytes = (MethodReference)code[i - 8].Operand;
            var toSingle = (MethodReference)code[i - 6].Operand;
            il.InsertBefore(ctor, il.Create(OpCodes.Ldloc, pair));
            il.InsertBefore(ctor, il.Create(OpCodes.Ldc_I4_S, (sbyte)32));
            il.InsertBefore(ctor, il.Create(OpCodes.Shr_Un));
            il.InsertBefore(ctor, il.Create(OpCodes.Conv_I4));
            il.InsertBefore(ctor, il.Create(OpCodes.Call, getBytes));
            il.InsertBefore(ctor, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(ctor, il.Create(OpCodes.Call, toSingle));
        }
        ClearRewindNote(body);
        Repairs.Cleanup.LongBranches(body);
        changed.Add(update);
        return 1;
    }

    // Recover the four scalar options whose default and boxed values were
    // joined as raw pointers. Keep the original Contains tests and enum parsing.
    static int RepairTweenArguments(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> errors)
    {
        var tween = module.GetType("DialogueriTween");
        var defaults = tween == null ? null : tween.NestedTypes.SingleOrDefault(t => t.Name == "Defaults");
        var method = tween == null ? null : tween.Methods.SingleOrDefault(m => m.Name == "RetrieveArgs" && m.HasBody);
        if (defaults == null || method == null)
        {
            errors.Add(Tag + ": missing DialogueriTween argument reader");
            return 0;
        }
        var body = method.Body;
        Repairs.Cleanup.LongBranches(body);
        var code = body.Instructions;
        var il = body.GetILProcessor();
        var get = code.Select(ins => ins.Operand as MethodReference).FirstOrDefault(m => m != null &&
            m.FullName == "System.Object System.Collections.Hashtable::get_Item(System.Object)");
        foreach (var option in new Dictionary<string, string> {
            { "time", "time" }, { "delay", "delay" }, { "islocal", "isLocal" }, { "ignoretimescale", "useRealTime" }
        })
        {
            var key = UniqueOrNull(code, ins => ins.OpCode == OpCodes.Ldstr && (string)ins.Operand == option.Key);
            var field = tween.Fields.SingleOrDefault(f => f.Name == option.Value && !f.IsStatic);
            var fallback = defaults.Fields.SingleOrDefault(f => f.Name == option.Value && f.IsStatic);
            var store = UniqueOrNull(code, ins => ins.OpCode == OpCodes.Stfld && ins.Operand == field);
            if (get == null || key == null || field == null || fallback == null || store == null ||
                field.FieldType.FullName != fallback.FieldType.FullName ||
                Convert.ToString(key.Next.Operand) != "System.Boolean System.Collections.Hashtable::Contains(System.Object)" ||
                key.Next.Next.OpCode != OpCodes.Brtrue || code.IndexOf(store) <= code.IndexOf(key) ||
                !code.Skip(code.IndexOf(key)).Take(code.IndexOf(store) - code.IndexOf(key))
                    .Any(ins => ins.Operand as string == "__unboxed()"))
            {
                errors.Add(Tag + ": unexpected DialogueriTween option " + option.Key);
                return 0;
            }
            var branch = key.Next.Next;
            var start = code.IndexOf(branch);
            ClearInstructions(body, start, code.IndexOf(store) - start);
            var useDefault = il.Create(OpCodes.Ldsfld, fallback);
            var assign = il.Create(OpCodes.Ldarg_0);
            var value = new VariableDefinition(field.FieldType);
            body.Variables.Add(value);
            var save = il.Create(OpCodes.Stloc, value);
            foreach (var ins in new[] {
                il.Create(OpCodes.Brfalse, useDefault),
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldfld, tween.Fields.Single(f => f.Name == "tweenArguments")),
                il.Create(OpCodes.Ldstr, option.Key),
                il.Create(OpCodes.Callvirt, get),
                il.Create(OpCodes.Unbox_Any, field.FieldType),
                il.Create(OpCodes.Br, save),
                useDefault, save, assign, il.Create(OpCodes.Ldloc, value)
            }) il.InsertBefore(store, ins);
        }
        changed.Add(method);
        return 1;
    }

    static int RepairMainMenuAndGameplayGaps(ModuleDefinition module, ISet<MethodDefinition> changed,
                                             List<string> log, List<string> errors)
    {
        int n = 0;
        AssemblyNameReference coreAsm = module.AssemblyReferences.FirstOrDefault(r => r.Name == "UnityEngine.CoreModule");
        if (coreAsm == null) return 0;

        var mathfType = new TypeReference("UnityEngine", "Mathf", module, coreAsm);
        var mathfSin = new MethodReference("Sin", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfSin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var mathfCos = new MethodReference("Cos", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfCos.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var mathfAtan2 = new MethodReference("Atan2", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfAtan2.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        mathfAtan2.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var timeType = new TypeReference("UnityEngine", "Time", module, coreAsm);
        var timeUnscaled = new MethodReference("get_unscaledTime", module.TypeSystem.Single, timeType) { HasThis = false };

        var vec2Type = new TypeReference("UnityEngine", "Vector2", module, coreAsm) { IsValueType = true };
        var vec2Ctor = new MethodReference(".ctor", module.TypeSystem.Void, vec2Type) { HasThis = true };
        vec2Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        vec2Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var vec2Norm = new MethodReference("get_normalized", vec2Type, vec2Type) { HasThis = true };
        var vec2X = new FieldReference("x", module.TypeSystem.Single, vec2Type);
        var vec2Y = new FieldReference("y", module.TypeSystem.Single, vec2Type);

        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreAsm) { IsValueType = true };
        var vec3X = new FieldReference("x", module.TypeSystem.Single, vec3Type);
        var vec3Z = new FieldReference("z", module.TypeSystem.Single, vec3Type);

        // 1. Vector25 angle conversions
        TypeDefinition v25 = module.GetType("Vector25");
        // Native Angle normalizes first, returns 0 for zero and 360 for up,
        // then converts atan2(x, y) to degrees and wraps only negative x.
        var angle = v25 == null ? null : UniqueOrNull(v25.Methods, m => m.Name == "Angle" && m.Parameters.Count == 1 &&
            m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector2");
        const string atan2 = "0x180258308";
        const string sin = "0x180256030";
        const string cos = "0x180257270";
        if (angle == null || !angle.HasBody || angle.Body.Variables.Count <= 3 ||
            angle.Body.Variables[2].VariableType.MetadataType != MetadataType.Single ||
            angle.Body.Variables[3].VariableType.MetadataType != MetadataType.Single)
            errors.Add(Tag + ": expected Vector25.Angle(Vector2) with float locals 2 and 3");
        else
            n += RepairNativeFloats(angle, new[] { atan2, atan2 }, 2, i => new[] {
                Instruction.Create(OpCodes.Ldloc_2), // normalized x
                Instruction.Create(OpCodes.Ldloc_3), // normalized y
                Instruction.Create(OpCodes.Call, mathfAtan2)
            }, changed, errors);

        MethodDefinition atv = v25 != null ? v25.Methods.FirstOrDefault(m => m.Name == "AngleToVector" && m.HasBody) : null;
        if (atv != null)
        {
            atv.Body = new MethodBody(atv) { InitLocals = true };
            var vRad = new VariableDefinition(module.TypeSystem.Single);
            var vVec = new VariableDefinition(vec2Type);
            atv.Body.Variables.Add(vRad);
            atv.Body.Variables.Add(vVec);
            ILProcessor il = atv.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_R4, 0.0174532924f);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, vRad);
            il.Emit(OpCodes.Ldloc, vRad);
            il.Emit(OpCodes.Call, mathfSin);
            il.Emit(OpCodes.Ldloc, vRad);
            il.Emit(OpCodes.Call, mathfCos);
            il.Emit(OpCodes.Newobj, vec2Ctor);
            il.Emit(OpCodes.Stloc, vVec);
            il.Emit(OpCodes.Ldloca, vVec);
            il.Emit(OpCodes.Call, vec2Norm);
            il.Emit(OpCodes.Ret);
            changed.Add(atv);
            n++;
        }

        // The two foot placements use the same sine of the step phase.
        var walk = module.GetType("EnemyProceduralWalk");
        var phase = walk == null ? null : UniqueOrNull(walk.Fields, f => f.Name == "t" &&
            f.FieldType.MetadataType == MetadataType.Single);
        var lateUpdate = FindBody(walk, "LateUpdate", "EnemyProceduralWalk", errors);
        if (phase == null)
            errors.Add(Tag + ": expected EnemyProceduralWalk.t float field");
        else if (lateUpdate != null)
            n += RepairNativeFloats(lateUpdate, new[] { sin, sin }, 2, i => new[] {
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, phase),
                Instruction.Create(OpCodes.Ldc_R4, 3.1415927f), Instruction.Create(OpCodes.Mul),
                Instruction.Create(OpCodes.Call, mathfSin)
            }, changed, errors);

        // Temperature and pressure bars, then the two map marker pulses.
        var diagnostics = FindBody(module.GetType("Diagnostics"), "Update", "Diagnostics", errors);
        if (diagnostics != null)
            n += RepairNativeFloats(diagnostics, new[] { cos, sin }, 2, i => new[] {
                Instruction.Create(OpCodes.Call, timeUnscaled),
                Instruction.Create(OpCodes.Ldc_R4, i == 0 ? 0.5f : 5f),
                Instruction.Create(OpCodes.Mul), Instruction.Create(OpCodes.Call, i == 0 ? mathfCos : mathfSin)
            }, changed, errors);
        var minimap = FindBody(module.GetType("PersistentMinimapManager"), "Update", "PersistentMinimapManager", errors);
        if (minimap != null)
            n += RepairNativeFloats(minimap, new[] { sin, sin }, 2, i => new[] {
                Instruction.Create(OpCodes.Call, timeUnscaled), Instruction.Create(OpCodes.Ldc_R4, 10f),
                Instruction.Create(OpCodes.Mul), Instruction.Create(OpCodes.Call, mathfSin)
            }, changed, errors);

        // 2. EyeBallManager::Update(): replace 3 __native_0x180256030 (Mathf.Sin) sites
        TypeDefinition eb = module.GetType("EyeBallManager");
        MethodDefinition ebu = eb != null ? eb.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody) : null;
        if (ebu != null)
        {
            FieldDefinition fBreath = eb.Fields.FirstOrDefault(f => f.Name == "breathingSpeed");
            FieldDefinition fShake = eb.Fields.FirstOrDefault(f => f.Name == "shakeSpeed");
            FieldDefinition fVig = eb.Fields.FirstOrDefault(f => f.Name == "vignetteSpeed");
            if (fBreath != null && fShake != null && fVig != null)
            {
                MethodBody body = ebu.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();
                // Nop the 3 Effect calls and replace the 3 __undefined() + BitConverter::ToSingle sequences in order
                FieldDefinition[] speeds = new[] { fBreath, fShake, fVig };
                int undefIdx = 0;
                for (int i = 0; i + 1 < insns.Count; i++)
                {
                    if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__native_0x180256030"))
                    {
                        insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                        insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    }
                    else if (insns[i].OpCode == OpCodes.Ldstr && (string)insns[i].Operand == "__undefined()" &&
                             undefIdx < speeds.Length && i + 4 < insns.Count)
                    {
                        Instruction anchor = insns[i];
                        for (int k = 0; k <= 4; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                        Instruction cur = anchor;
                        foreach (Instruction ins in new[]
                        {
                            il.Create(OpCodes.Call, timeUnscaled),
                            il.Create(OpCodes.Ldarg_0),
                            il.Create(OpCodes.Ldfld, speeds[undefIdx]),
                            il.Create(OpCodes.Mul),
                            il.Create(OpCodes.Call, mathfSin),
                        })
                        {
                            il.InsertAfter(cur, ins);
                            cur = ins;
                        }
                        undefIdx++;
                    }
                }
                if (undefIdx == 3) { ClearRewindNote(body); changed.Add(ebu); n++; }
            }
        }

        // 3. AlternatePlayerController::Update(): replace 0x180258308 with Mathf.Atan2(V_63.x, V_63.y)
        TypeDefinition apc = module.GetType("AlternatePlayerController");
        MethodDefinition apcu = apc != null ? apc.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody) : null;
        if (apcu != null && apcu.Body.Variables.Count > 63)
        {
            MethodBody body = apcu.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            for (int i = 0; i + 6 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__native_0x180258308"))
                {
                    Instruction anchor = insns[i];
                    for (int k = 0; k <= 6; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloca, body.Variables[63]),
                        il.Create(OpCodes.Ldfld, vec2X),
                        il.Create(OpCodes.Ldloca, body.Variables[63]),
                        il.Create(OpCodes.Ldfld, vec2Y),
                        il.Create(OpCodes.Call, mathfAtan2),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    ClearRewindNote(body);
                    changed.Add(apcu);
                    n++;
                    break;
                }
            }
        }

        // 4. ThirdPersonCharacter::Move(Vector3 move): replace 0x180258308 with Mathf.Atan2(move.x, move.z)
        TypeDefinition tpc = module.GetType("ThirdPersonCharacter");
        MethodDefinition tpcm = tpc != null ? tpc.Methods.FirstOrDefault(m => m.Name == "Move" && m.HasBody && m.Parameters.Count == 1) : null;
        if (tpcm != null)
        {
            MethodBody body = tpcm.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            for (int i = 0; i + 7 < insns.Count; i++)
            {
                if (insns[i].OpCode == OpCodes.Ldstr && ((string)insns[i].Operand).Contains("__native_0x180258308"))
                {
                    // Nop `ldstr 0x180258308; call Effect` (i..i+1), keep `ldarg.0` (i+2), nop `ldstr __undefined..ToSingle` (i+3..i+7)
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction anchor = insns[i + 3];
                    for (int k = 3; k <= 7; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                    // InverseTransformDirection can turn a zero axis into -0. Atan2(+0, -0)
                    // then requests a half-turn while idle. Preserve the angle for all movement.
                    Instruction moving = il.Create(OpCodes.Ldarga, tpcm.Parameters[0]);
                    Instruction done = insns[i + 4];
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldarga, tpcm.Parameters[0]),
                        il.Create(OpCodes.Ldfld, vec3X),
                        il.Create(OpCodes.Ldc_R4, 0f),
                        il.Create(OpCodes.Bne_Un, moving),
                        il.Create(OpCodes.Ldarga, tpcm.Parameters[0]),
                        il.Create(OpCodes.Ldfld, vec3Z),
                        il.Create(OpCodes.Ldc_R4, 0f),
                        il.Create(OpCodes.Bne_Un, moving),
                        il.Create(OpCodes.Ldc_R4, 0f),
                        il.Create(OpCodes.Br, done),
                        moving,
                        il.Create(OpCodes.Ldfld, vec3X),
                        il.Create(OpCodes.Ldarga, tpcm.Parameters[0]),
                        il.Create(OpCodes.Ldfld, vec3Z),
                        il.Create(OpCodes.Call, mathfAtan2),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    ClearRewindNote(body);
                    changed.Add(tpcm);
                    n++;
                    break;
                }
            }
        }

        // 5. PlayerAim
        TypeDefinition pa = module.GetType("PlayerAim");
        var input = pa == null ? null : UniqueOrNull(pa.Fields, f => f.Name == "input" &&
            f.FieldType.FullName == "UnityEngine.Vector2");
        if (input == null)
            errors.Add(Tag + ": expected PlayerAim.input Vector2 field");
        foreach (var name in new[] { "Assisted", "Unassisted" })
        {
            var aim = FindBody(pa, name, "PlayerAim", errors);
            if (aim == null || input == null) continue;
            // The other branches already store the tank/mouse turn in this
            // local before the shared pcs.aimTurn assignment. This path uses radians.
            int turn = aim.Name == "Assisted" ? 3 : 1;
            if (aim.Body.Variables.Count <= turn || aim.Body.Variables[turn].VariableType.MetadataType != MetadataType.Single)
            {
                errors.Add(Tag + ": expected float local " + turn + " in " + aim.FullName);
                continue;
            }
            n += RepairNativeFloats(aim, new[] { atan2 }, 0, i => new[] {
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, input),
                Instruction.Create(OpCodes.Ldfld, vec2X),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, input),
                Instruction.Create(OpCodes.Ldfld, vec2Y),
                Instruction.Create(OpCodes.Call, mathfAtan2),
                Instruction.Create(OpCodes.Stloc, aim.Body.Variables[turn])
            }, changed, errors);
        }

        n += RepairAimDistances(pa == null ? null : UniqueOrNull(pa.Methods, m => m.Name == "NonAllocSphere"), vec3Type, changed, errors);
        MethodDefinition plu = pa != null ? pa.Methods.FirstOrDefault(m => m.Name == "LateUpdate" && m.HasBody) : null;
        if (plu != null)
        {
            FieldDefinition fCharAxis = pa.Fields.FirstOrDefault(f => f.Name == "charAxis");
            FieldDefinition fReload = pa.Fields.FirstOrDefault(f => f.Name == "reloading");
            FieldDefinition fAimIk = pa.Fields.FirstOrDefault(f => f.Name == "aimIK");
            FieldDefinition fChar = pa.Fields.FirstOrDefault(f => f.Name == "character");
            FieldDefinition fRanged = pa.Fields.FirstOrDefault(f => f.Name == "rangedAttack");
            FieldDefinition fCursor = pa.Fields.FirstOrDefault(f => f.Name == "mouseAimCursor");
            TypeDefinition patkTd = module.GetType("PlayerAttack");
            FieldDefinition fStaticReload = patkTd != null ? patkTd.Fields.FirstOrDefault(f => f.IsStatic && f.Name == "reloading") : null;
            FieldDefinition fAiming = patkTd != null ? patkTd.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "aiming") : null;
            TypeDefinition pacTd = module.GetType("PersistentAimCursor");
            FieldDefinition fPacUse = pacTd != null ? pacTd.Fields.FirstOrDefault(f => f.Name == "use") : null;
            FieldDefinition fPacInst = pacTd != null ? pacTd.Fields.FirstOrDefault(f => f.Name == "instance") : null;
            TypeDefinition psTd = module.GetType("PlayerState");
            FieldDefinition fPsInput = psTd != null ? psTd.Fields.FirstOrDefault(f => f.Name == "input") : null;
            TypeDefinition caTd = module.GetType("CharacterAction");
            FieldDefinition fLastDev = caTd != null ? caTd.Fields.FirstOrDefault(f => f.Name == "lastActiveController") : null;

            MethodReference mDeltaTime = FindCall(plu, "System.Single UnityEngine.Time::get_deltaTime()");
            MethodReference mGetFwd = FindCall(plu, "UnityEngine.Vector3 UnityEngine.Transform::get_forward()");
            MethodReference mInvDir = FindCall(plu, "UnityEngine.Vector3 UnityEngine.Transform::InverseTransformDirection(UnityEngine.Vector3)");
            MethodReference mMoveTow = FindCall(plu, "UnityEngine.Vector3 UnityEngine.Vector3::MoveTowards(UnityEngine.Vector3,UnityEngine.Vector3,System.Single)");
            MethodReference mGetPos = FindCall(plu, "UnityEngine.Vector3 UnityEngine.Transform::get_position()");
            MethodReference mSetPos = FindCall(plu, "System.Void UnityEngine.Transform::set_position(UnityEngine.Vector3)");

            FieldReference fSolver = null, fSolverTr = null, fSolverAxis = null;
            foreach (Instruction ins in plu.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                if (fr == null) continue;
                if (fr.Name == "solver") fSolver = fr;
                else if (fr.Name == "transform" && fr.DeclaringType.Name == "IKSolverAim") fSolverTr = fr;
                else if (fr.Name == "axis" && fr.DeclaringType.Name == "IKSolverAim") fSolverAxis = fr;
            }

            if (fCharAxis != null && fReload != null && fAimIk != null && fChar != null && fRanged != null &&
                fCursor != null && fStaticReload != null && fAiming != null && fPacUse != null && fPacInst != null &&
                fPsInput != null && fLastDev != null && mDeltaTime != null && mGetFwd != null && mInvDir != null &&
                mMoveTow != null && mGetPos != null && mSetPos != null && fSolver != null && fSolverTr != null && fSolverAxis != null)
            {
                plu.Body = new MethodBody(plu) { InitLocals = true };
                var vTarget = new VariableDefinition(vec3Type);
                plu.Body.Variables.Add(vTarget);
                ILProcessor il = plu.Body.GetILProcessor();

                Instruction isReload = il.Create(OpCodes.Ldarg_0);
                Instruction afterTarget = il.Create(OpCodes.Ldarg_0);
                Instruction done = il.Create(OpCodes.Ret);

                il.Emit(OpCodes.Ldsfld, fStaticReload);
                il.Emit(OpCodes.Brtrue, isReload);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stfld, fReload);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fCharAxis);
                il.Emit(OpCodes.Stloc, vTarget);
                il.Emit(OpCodes.Br, afterTarget);

                il.Append(isReload);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stfld, fReload);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fAimIk);
                il.Emit(OpCodes.Ldfld, fSolver);
                il.Emit(OpCodes.Ldfld, fSolverTr);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fChar);
                il.Emit(OpCodes.Callvirt, mGetFwd);
                il.Emit(OpCodes.Callvirt, mInvDir);
                il.Emit(OpCodes.Stloc, vTarget);

                il.Append(afterTarget);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fCharAxis);
                il.Emit(OpCodes.Ldloc, vTarget);
                il.Emit(OpCodes.Call, mDeltaTime);
                il.Emit(OpCodes.Call, mMoveTow);
                il.Emit(OpCodes.Stfld, fCharAxis);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fAimIk);
                il.Emit(OpCodes.Ldfld, fSolver);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fCharAxis);
                il.Emit(OpCodes.Stfld, fSolverAxis);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fRanged);
                il.Emit(OpCodes.Ldfld, fAiming);
                il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldsfld, fPacUse);
                il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldsfld, fPsInput);
                il.Emit(OpCodes.Ldfld, fLastDev);
                il.Emit(OpCodes.Brtrue, done);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fCursor);
                il.Emit(OpCodes.Ldsfld, fPacInst);
                il.Emit(OpCodes.Callvirt, mGetPos);
                il.Emit(OpCodes.Callvirt, mSetPos);
                il.Append(done);
                changed.Add(plu);
                n++;
            }
        }

        // 6. LayoutSwitcher::GetBinding(bool Keyboard, int action, bool positive): clean binding-name lookup
        TypeDefinition ls = module.GetType("LayoutSwitcher");
        MethodDefinition lsgb = ls != null ? ls.Methods.FirstOrDefault(m =>
            m.Name == "GetBinding" && m.IsStatic && m.HasBody && m.Parameters.Count == 3 &&
            m.Parameters[1].ParameterType.MetadataType == MetadataType.Int32) : null;
        if (lsgb != null)
        {
            TypeDefinition psTd = module.GetType("PlayerState");
            FieldDefinition fPsInput = psTd != null ? psTd.Fields.FirstOrDefault(f => f.Name == "input") : null;
            FieldReference fPlayer = null, fCtrls = null, fMaps = null;
            MethodReference mGetBtnMaps = null, mGetElemName = null;
            foreach (Instruction ins in lsgb.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                var mr = ins.Operand as MethodReference;
                if (fr != null && fr.Name == "player") fPlayer = fr;
                if (fr != null && fr.Name == "controllers") fCtrls = fr;
                if (fr != null && fr.Name == "maps") fMaps = fr;
                if (mr != null && mr.Name == "GetButtonMapsWithAction" && mr.Parameters.Count == 4) mGetBtnMaps = mr;
                if (mr != null && mr.Name == "get_elementIdentifierName") mGetElemName = mr;
            }
            if (fPsInput != null && fPlayer != null && fCtrls != null && fMaps != null && mGetBtnMaps != null && mGetElemName != null)
            {
                var listGit = (GenericInstanceType)mGetBtnMaps.Parameters[3].ParameterType;
                if (!listGit.ElementType.HasGenericParameters)
                    listGit.ElementType.GenericParameters.Add(new GenericParameter("T", listGit.ElementType));
                var listCtor = new MethodReference(".ctor", module.TypeSystem.Void, listGit) { HasThis = true };
                var listCount = new MethodReference("get_Count", module.TypeSystem.Int32, listGit) { HasThis = true };
                var listItem = new MethodReference("get_Item", listGit.ElementType.GenericParameters[0], listGit) { HasThis = true };
                listItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                lsgb.Body = new MethodBody(lsgb) { InitLocals = true };
                var vList = new VariableDefinition(listGit);
                lsgb.Body.Variables.Add(vList);
                ILProcessor il = lsgb.Body.GetILProcessor();
                Instruction retEmpty = il.Create(OpCodes.Ldstr, "");
                Instruction useJoy = il.Create(OpCodes.Ldc_I4_2);
                Instruction afterType = il.Create(OpCodes.Ldarg_1);

                il.Emit(OpCodes.Ldsfld, fPsInput);
                il.Emit(OpCodes.Brfalse, retEmpty);
                il.Emit(OpCodes.Ldsfld, fPsInput);
                il.Emit(OpCodes.Ldfld, fPlayer);
                il.Emit(OpCodes.Brfalse, retEmpty);
                il.Emit(OpCodes.Newobj, listCtor);
                il.Emit(OpCodes.Stloc, vList);

                il.Emit(OpCodes.Ldsfld, fPsInput);
                il.Emit(OpCodes.Ldfld, fPlayer);
                il.Emit(OpCodes.Ldfld, fCtrls);
                il.Emit(OpCodes.Ldfld, fMaps);
                il.Emit(OpCodes.Ldarg_0); // Keyboard bool
                il.Emit(OpCodes.Brfalse, useJoy);
                il.Emit(OpCodes.Ldc_I4_0); // ControllerType.Keyboard
                il.Emit(OpCodes.Br, afterType);
                il.Append(useJoy);
                il.Append(afterType);
                il.Emit(OpCodes.Ldc_I4_1); // skipDisabledMaps
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Callvirt, mGetBtnMaps);
                il.Emit(OpCodes.Pop);

                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Callvirt, listCount);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ble, retEmpty);
                // The directional keyboard actions use paired button maps. The
                // prompt's positive flag selects the first or second map in list
                // order. Ordinary buttons and single bindings use the first map.
                Instruction first = il.Create(OpCodes.Ldc_I4_0);
                Instruction paired = il.Create(OpCodes.Ldloc, vList);
                Instruction fetch = il.Create(OpCodes.Callvirt, listItem);
                il.Emit(OpCodes.Ldloc, vList);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brfalse, first);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Brtrue, first);
                // Same axis action IDs as the directional branch in GetBinding.
                foreach (int axis in new[] { 0, 1, 22, 27, 28 })
                {
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I4, axis);
                    il.Emit(OpCodes.Beq, paired);
                }
                il.Emit(OpCodes.Br, first);
                il.Append(paired);
                il.Emit(OpCodes.Callvirt, listCount);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ble, first);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Br, fetch);
                il.Append(first);
                il.Append(fetch);
                il.Emit(OpCodes.Callvirt, mGetElemName);
                il.Emit(OpCodes.Ret);

                il.Append(retEmpty);
                il.Emit(OpCodes.Ret);
                changed.Add(lsgb);
                n++;
            }
        }

        // 7. The LUT cache, generator and keyword selection are intact. Only the
        // final exposure assignment lost the by-value copy of Settings. The shader
        // expects a linear multiplier, with each stop doubling the intensity.
        TypeDefinition cgc = module.GetType("UnityEngine.PostProcessing.ColorGradingComponent");
        TypeDefinition gradingModel = module.GetType("UnityEngine.PostProcessing.ColorGradingModel");
        var prepare = cgc.Methods.Single(m => m.Name == "Prepare" && m.HasBody);
        var gradingCode = prepare.Body.Instructions;
        var cut = gradingCode.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "__frame()");
        var setVector = cut == null || cut.Previous == null ? null : cut.Previous.Operand as MethodReference;
        if (setVector == null || setVector.DeclaringType.FullName != "UnityEngine.Material" ||
            setVector.Name != "SetVector" || cut.Next == null || !IsFrameCall(cut.Next))
        {
            errors.Add(Tag + ": unexpected ColorGradingComponent.Prepare exposure block");
        }
        else
        {
            var model = prepare.Body.Variables.Single(v => v.VariableType.FullName == gradingModel.FullName);
            var settings = gradingModel.NestedTypes.Single(t => t.Name == "Settings");
            var basic = gradingModel.NestedTypes.Single(t => t.Name == "BasicSettings");
            var getSettings = gradingModel.Methods.Single(m => m.Name == "get_settings");
            var exposureId = gradingCode.Select(i => i.Operand).OfType<FieldReference>().Single(f => f.Name == "_ExposureEV");
            var setFloat = gradingCode.Select(i => i.Operand).OfType<MethodReference>()
                .Single(m => m.Name == "SetFloat" && m.DeclaringType.FullName == "UnityEngine.Material");
            var pow = new MethodReference("Pow", module.TypeSystem.Single, mathfType);
            pow.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            pow.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            var copy = new VariableDefinition(settings);
            prepare.Body.Variables.Add(copy);
            ClearRewindNote(prepare.Body);
            int first = gradingCode.IndexOf(cut);
            while (gradingCode.Count > first) gradingCode.RemoveAt(gradingCode.Count - 1);

            var il = prepare.Body.GetILProcessor();
            il.Emit(OpCodes.Ldloc, model);
            il.Emit(OpCodes.Callvirt, getSettings);
            il.Emit(OpCodes.Stloc, copy);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, exposureId);
            il.Emit(OpCodes.Ldc_R4, 2f);
            il.Emit(OpCodes.Ldloca, copy);
            il.Emit(OpCodes.Ldflda, settings.Fields.Single(f => f.Name == "basic"));
            il.Emit(OpCodes.Ldfld, basic.Fields.Single(f => f.Name == "postExposure"));
            il.Emit(OpCodes.Call, pow);
            il.Emit(OpCodes.Callvirt, setFloat);
            il.Emit(OpCodes.Ret);
            changed.Add(prepare);
            log.Add(Tag + " restored ColorGradingComponent.Prepare LUT and exposure");
            n++;
        }

        // 8. Rotorz.Tile.OrientationUtility::HasRotationalSymmetry(int, int): Rewind expanded bitwise rotation into
        //    801k lines of C++ (24 MiB single TU). Replace with exact equivalent 4-rotation check via RotateClockwise.
        TypeDefinition rou = module.GetType("Rotorz.Tile.OrientationUtility");
        if (rou != null)
        {
            MethodDefinition hrs = rou.Methods.FirstOrDefault(
                m => m.Name == "HasRotationalSymmetry" && m.IsStatic && m.HasBody && m.Parameters.Count == 2);
            MethodDefinition rotCw = rou.Methods.FirstOrDefault(
                m => m.Name == "RotateClockwise" && m.IsStatic && m.Parameters.Count == 2);
            if (hrs == null || rotCw == null)
                throw new InvalidOperationException("Cannot install the tile rotation repair.");
            hrs.Body = new MethodBody(hrs) { InitLocals = true };
            ILProcessor il = hrs.Body.GetILProcessor();
            Instruction retTrue = il.Create(OpCodes.Ldc_I4_1);
            // if (a == b) return true;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Beq, retTrue);
            // if (RotateClockwise(a, 1) == b) return true;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, rotCw);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Beq, retTrue);
            // if (RotateClockwise(a, 2) == b) return true;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Call, rotCw);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Beq, retTrue);
            // return RotateClockwise(a, 3) == b;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.Call, rotCw);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.Ret);
            il.Append(retTrue);
            il.Emit(OpCodes.Ret);
            changed.Add(hrs);
            n++;
        }

        // 9. KolibriManager::Update(): replace 2 __native_0x180256030 (Mathf.Sin) sites on sanityOverride.{x,y}
        TypeDefinition kmTd = module.GetType("KolibriManager");
        MethodDefinition kmu = kmTd != null ? kmTd.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody) : null;
        if (kmu != null)
        {
            FieldDefinition fSanityTime = kmTd.Fields.FirstOrDefault(f => f.Name == "sanityTime");
            FieldDefinition fSanityOff = kmTd.Fields.FirstOrDefault(f => f.Name == "sanityOffset");
            if (fSanityTime != null && fSanityOff != null)
            {
                MethodBody body = kmu.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();
                int fixedSites = 0;
                for (int i = 0; i + 8 < insns.Count; i++)
                {
                    if (insns[i].OpCode != OpCodes.Ldstr) continue;
                    string s = insns[i].Operand as string;
                    if (s == null || !s.Contains("__native_0x180256030")) continue;
                    bool withOffset = s.Contains("sanityOffset");
                    // Pattern: [i] ldstr __native; [i+1] call Effect; [i+2] ldarg.0; [i+3] ldflda sanityOverride;
                    //          [i+4..i+8] ldstr "__undefined()", call Opaque, GetBytes, ldc.i4.0, ToSingle; [i+9] stfld
                    if (insns[i + 4].OpCode != OpCodes.Ldstr || (string)insns[i + 4].Operand != "__undefined()") continue;
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction anchor = insns[i + 4];
                    for (int k = 4; k <= 8; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                    Instruction cur = anchor;
                    var seq = new List<Instruction>
                    {
                        il.Create(OpCodes.Call, timeUnscaled),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fSanityTime),
                        il.Create(OpCodes.Mul),
                        il.Create(OpCodes.Ldc_R4, 3.1415927f),
                        il.Create(OpCodes.Mul),
                    };
                    if (withOffset)
                    {
                        seq.Add(il.Create(OpCodes.Ldarg_0));
                        seq.Add(il.Create(OpCodes.Ldfld, fSanityOff));
                        seq.Add(il.Create(OpCodes.Mul));
                    }
                    seq.Add(il.Create(OpCodes.Call, mathfSin));
                    foreach (Instruction ins in seq) { il.InsertAfter(cur, ins); cur = ins; }
                    fixedSites++;
                }
                if (fixedSites == 2) { ClearRewindNote(body); changed.Add(kmu); n++; }
                else errors.Add(Tag + ": KolibriManager::Update expected 2 Sin sites, fixed " + fixedSites);
            }
        }

        // 10. LAB_Waage::Spring(float, float, float): replace __native_0x180256030 with Mathf.Sin((((V_0*2.5f)*V_0*V_0)+0.2f)*V_2)
        TypeDefinition lwTd = module.GetType("LAB_Waage");
        MethodDefinition lws = lwTd != null ? lwTd.Methods.FirstOrDefault(m => m.Name == "Spring" && m.HasBody && m.Parameters.Count == 3) : null;
        if (lws != null && lws.Body.Variables.Count >= 3)
        {
            MethodBody body = lws.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            bool patched = false;
            for (int i = 0; i + 6 < insns.Count; i++)
            {
                if (insns[i].OpCode != OpCodes.Ldstr) continue;
                string s = insns[i].Operand as string;
                if (s == null || !s.Contains("__native_0x180256030")) continue;
                if (insns[i + 2].OpCode != OpCodes.Ldstr || (string)insns[i + 2].Operand != "__undefined()") continue;
                Instruction anchor = insns[i];
                for (int k = 0; k <= 6; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                Instruction cur = anchor;
                foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Ldloc_0),
                    il.Create(OpCodes.Ldc_R4, 2.5f),
                    il.Create(OpCodes.Mul),
                    il.Create(OpCodes.Ldloc_0),
                    il.Create(OpCodes.Mul),
                    il.Create(OpCodes.Ldloc_0),
                    il.Create(OpCodes.Mul),
                    il.Create(OpCodes.Ldc_R4, 0.2f),
                    il.Create(OpCodes.Add),
                    il.Create(OpCodes.Ldloc_2),
                    il.Create(OpCodes.Mul),
                    il.Create(OpCodes.Call, mathfSin),
                })
                {
                    il.InsertAfter(cur, ins);
                    cur = ins;
                }
                ClearRewindNote(body);
                changed.Add(lws);
                n++;
                patched = true;
                break;
            }
            if (!patched) errors.Add(Tag + ": could not patch LAB_Waage::Spring");
        }

        // 11. EnemyController::Update(): replace __native_0x180258308 with Mathf.Atan2(lurePositionLookAt.x, lurePositionLookAt.y)
        TypeDefinition ecTd = module.GetType("EnemyController");
        if (ecTd == null)
            errors.Add(Tag + ": missing EnemyController");
        else
        {
            FieldDefinition fLureLook = ecTd.Fields.FirstOrDefault(f => f.Name == "lurePositionLookAt");
            MethodDefinition ecu = ecTd.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
            if (ecu != null && fLureLook != null)
            {
                MethodBody body = ecu.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();
                bool patched = false;
                for (int i = 0; i + 8 < insns.Count; i++)
                {
                    if (insns[i].OpCode != OpCodes.Ldstr) continue;
                    string s = insns[i].Operand as string;
                    if (s == null || !s.Contains("__native_0x180258308")) continue;
                    if (insns[i + 4].OpCode != OpCodes.Ldstr || (string)insns[i + 4].Operand != "__undefined()") continue;
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                    Instruction anchor = insns[i + 4];
                    for (int k = 4; k <= 8; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldflda, fLureLook),
                        il.Create(OpCodes.Ldfld, vec2X),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldflda, fLureLook),
                        il.Create(OpCodes.Ldfld, vec2Y),
                        il.Create(OpCodes.Call, mathfAtan2),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    ClearRewindNote(body);
                    changed.Add(ecu);
                    n++;
                    patched = true;
                    break;
                }
                if (!patched) errors.Add(Tag + ": could not patch EnemyController::Update");
            }

            // Both reads of AimTarget.localPosition are intentional. Movement and
            // TrackAndAttack pass atan2(first.x, second.z) in radians to Clamp.
            var tracking = UniqueOrNull(ecTd.NestedTypes, t => t.Name.StartsWith("<TrackAndAttack>d__", StringComparison.Ordinal));
            var movement = UniqueOrNull(ecTd.Methods, m => m.Name == "Movement" && m.Parameters.Count == 0);
            if (movement == null || !movement.HasBody)
                errors.Add(Tag + ": expected EnemyController.Movement() body");
            var moveNext = FindBody(tracking, "MoveNext", "EnemyController.TrackAndAttack", errors);
            foreach (var ecm in new[] { movement, moveNext })
            {
                if (ecm == null || !ecm.HasBody) continue;
                var code = ecm.Body.Instructions;
                var native = UniqueOrNull(code, ins => ins.OpCode == OpCodes.Ldstr && ins.Operand is string &&
                    ((string)ins.Operand).StartsWith("__native_" + atan2 + "(", StringComparison.Ordinal));
                int site = native == null ? -1 : code.IndexOf(native);
                if (site < 9 || site + 4 >= code.Count)
                {
                    errors.Add(Tag + ": expected one complete atan2 site in " + ecm.FullName);
                    continue;
                }
                var x = code[site - 9].Operand as VariableDefinition;
                var pos = code[site - 4].Operand as VariableDefinition;
                if (x == null || pos == null || x.VariableType.MetadataType != MetadataType.Single ||
                    pos.VariableType.FullName != vec3Type.FullName || code[site + 4].Operand as string != "__undefined()")
                {
                    errors.Add(Tag + ": unexpected aim locals in " + ecm.FullName);
                    continue;
                }
                n += RepairNativeFloats(ecm, new[] { atan2 }, 1, i => new[] {
                    Instruction.Create(OpCodes.Ldloc, x),
                    Instruction.Create(OpCodes.Ldloca, pos),
                    Instruction.Create(OpCodes.Ldfld, vec3Z),
                    Instruction.Create(OpCodes.Call, mathfAtan2)
                }, changed, errors);
            }
        }

        // Launch inlines GenerateID. Both lost the character index to a native
        // floor call. Range(int,int) already returns an integer, so keep the
        // original exclusive upper bound and the existing conv.i4 and loop.
        var tween = module.GetType("DialogueriTween");
        var random = new TypeReference("UnityEngine", "Random", module, coreAsm);
        var range = new MethodReference("Range", module.TypeSystem.Int32, random);
        range.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        range.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        foreach (string name in new[] { "Launch", "GenerateID" })
        {
            var method = tween == null ? null : UniqueOrNull(tween.Methods, m => m.Name == name);
            if (method == null || !method.HasBody || method.Body.Variables.Count < 4 ||
                method.Body.Variables[2].VariableType.FullName != "System.Char[]" ||
                method.Body.Variables[3].VariableType.MetadataType != MetadataType.Int32 ||
                !method.Body.Instructions.Any(ins => ins.OpCode == OpCodes.Ldstr &&
                    ((string)ins.Operand).Contains("Random.Range(0, (")))
            {
                errors.Add(Tag + ": expected DialogueriTween." + name + " random ID loop");
                continue;
            }
            n += RepairNativeFloats(method, new[] { "0x180257770" }, 1, i => new[] {
                Instruction.Create(OpCodes.Ldc_I4_0),
                Instruction.Create(OpCodes.Ldloc_3), // alphabet length
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.Sub),
                Instruction.Create(OpCodes.Call, range)
            }, changed, errors);
        }

        // 13. BlackSleekGuiSubs::onDialogueTextPhaseHandler(DialoguerTextData) (called via ObservationDialogue::Update -> Dialogue::StartDialogue):
        //     replace both `__call_indirect(__vtable(), t59, ...)` + `__receiver(t60/t61)` with `((Match)vMatch).Groups`.
        TypeDefinition bsgTd = module.GetType("BlackSleekGuiSubs");
        MethodDefinition bsgH = bsgTd != null ? bsgTd.Methods.FirstOrDefault(m => m.Name == "onDialogueTextPhaseHandler" && m.HasBody) : null;
        if (bsgH != null)
        {
            MethodBody body = bsgH.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();

            TypeReference groupCollType = null;
            foreach (Instruction ins in insns)
            {
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "System.Text.RegularExpressions.GroupCollection")
                {
                    groupCollType = mr.DeclaringType;
                    break;
                }
            }
            if (groupCollType != null)
            {
                var matchType = new TypeReference("System.Text.RegularExpressions", "Match", module, groupCollType.Scope);
                var getGroups = new MethodReference("get_Groups", groupCollType, matchType) { HasThis = true };
                VariableDefinition vMatch = null;
                int fixedSites = 0;
                for (int i = 1; i + 4 < insns.Count; i++)
                {
                    if (insns[i].OpCode != OpCodes.Ldstr) continue;
                    string s = insns[i].Operand as string;
                    if (s == null || !s.Contains("__call_indirect(__vtable()")) continue;
                    if (vMatch == null)
                        vMatch = insns[i - 1].Operand as VariableDefinition;
                    if (vMatch == null) break;
                    if (insns[i + 3].OpCode != OpCodes.Ldstr || !((string)insns[i + 3].Operand).Contains("__receiver(")) continue;

                    Instruction anchor = insns[i];
                    for (int k = 0; k <= 4; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, vMatch),
                        il.Create(OpCodes.Castclass, matchType),
                        il.Create(OpCodes.Callvirt, getGroups),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    fixedSites++;
                }
                if (fixedSites == 2) { ClearRewindNote(body); changed.Add(bsgH); n++; }
                else errors.Add(Tag + ": BlackSleekGuiSubs::onDialogueTextPhaseHandler expected 2 __call_indirect sites, fixed " + fixedSites);
            }
        }

        // 14. Dialogue::{StartDialogue,CallDialogue}: fix `unbox.any System.Int32` on boxed DialoguerDialogues enum
        TypeDefinition dlgTd = module.GetType("Dialogue");
        if (dlgTd != null)
        {
            FieldDefinition fDlg = dlgTd.Fields.FirstOrDefault(f => f.Name == "_dialogue");
            if (fDlg != null)
            {
                foreach (string mName in new[] { "StartDialogue", "CallDialogue" })
                {
                    MethodDefinition dm = dlgTd.Methods.FirstOrDefault(m => m.Name == mName && m.HasBody);
                    if (dm == null) continue;
                    bool touched = false;
                    foreach (Instruction ins in dm.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Unbox_Any && ins.Operand is TypeReference &&
                            ((TypeReference)ins.Operand).FullName == "System.Int32")
                        {
                            ins.Operand = fDlg.FieldType;
                            touched = true;
                        }
                    }
                    if (touched) { ClearRewindNote(dm.Body); changed.Add(dm); n++; }
                }
            }
        }

        // 15. ROT_Mural::Update() & SetState(): guard null moons[] / elements / Transform fields so Update never throws NRE
        TypeDefinition rmTd = module.GetType("ROT_Mural");
        if (rmTd != null)
        {
            TypeDefinition moonTd = rmTd.NestedTypes.FirstOrDefault(t => t.Name == "Moon");
            MethodDefinition rmUpd = rmTd.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition rmSet = rmTd.Methods.FirstOrDefault(m => m.Name == "SetState" && m.HasBody && m.Parameters.Count == 2);
            FieldDefinition fMoons = rmTd.Fields.FirstOrDefault(f => f.Name == "moons");
            FieldDefinition fPos = rmTd.Fields.FirstOrDefault(f => f.Name == "positions");
            FieldDefinition fSpeed = rmTd.Fields.FirstOrDefault(f => f.Name == "MoonTurnSpeed");
            FieldDefinition fBusy = rmTd.Fields.FirstOrDefault(f => f.Name == "busy");
            FieldDefinition fFin = rmTd.Fields.FirstOrDefault(f => f.Name == "finished");
            FieldDefinition fSolved = rmTd.Fields.FirstOrDefault(f => f.Name == "onSolved");
            if (moonTd != null && rmUpd != null && fMoons != null && fPos != null && fSpeed != null &&
                fBusy != null && fFin != null && fSolved != null)
            {
                FieldDefinition fMRot = moonTd.Fields.FirstOrDefault(f => f.Name == "Rot");
                FieldDefinition fMState = moonTd.Fields.FirstOrDefault(f => f.Name == "State");
                FieldDefinition fMPos = moonTd.Fields.FirstOrDefault(f => f.Name == "Pos");
                FieldDefinition fMDes = moonTd.Fields.FirstOrDefault(f => f.Name == "DesiredPos");
                FieldDefinition fMMoon = moonTd.Fields.FirstOrDefault(f => f.Name == "moon");
                FieldDefinition fMTiny = moonTd.Fields.FirstOrDefault(f => f.Name == "tiny");
                FieldDefinition fMRing = moonTd.Fields.FirstOrDefault(f => f.Name == "Ring");
                MethodReference mAbs = FindCall(rmUpd, "System.Single System.Math::Abs(System.Single)");
                MethodReference mDt = FindCall(rmUpd, "System.Single UnityEngine.Time::get_deltaTime()");
                MethodReference mMta = FindCall(rmUpd, "System.Single UnityEngine.Mathf::MoveTowardsAngle(System.Single,System.Single,System.Single)");
                MethodReference mEuler = FindCall(rmUpd, "UnityEngine.Quaternion UnityEngine.Quaternion::Euler(System.Single,System.Single,System.Single)");
                MethodReference mSetLocRot = FindCall(rmUpd, "System.Void UnityEngine.Transform::set_localRotation(UnityEngine.Quaternion)");
                MethodReference mInvoke = FindCall(rmUpd, "System.Void UnityEngine.Events.UnityEvent::Invoke()");

                if (fMRot != null && fMState != null && fMPos != null && fMDes != null &&
                    fMMoon != null && fMTiny != null && fMRing != null &&
                    mAbs != null && mDt != null && mMta != null && mEuler != null && mSetLocRot != null && mInvoke != null)
                {
                    var uObjType = new TypeReference("UnityEngine", "Object", module, coreAsm);
                    var uObjNeq = new MethodReference("op_Inequality", module.TypeSystem.Boolean, uObjType) { HasThis = false };
                    uObjNeq.Parameters.Add(new ParameterDefinition(uObjType));
                    uObjNeq.Parameters.Add(new ParameterDefinition(uObjType));

                    rmUpd.Body = new MethodBody(rmUpd) { InitLocals = true };
                    var vMoons = new VariableDefinition(fMoons.FieldType);
                    var vPos = new VariableDefinition(fPos.FieldType);
                    var vI = new VariableDefinition(module.TypeSystem.Int32);
                    var vAllSolved = new VariableDefinition(module.TypeSystem.Boolean);
                    var vAnyMoving = new VariableDefinition(module.TypeSystem.Boolean);
                    var vMoon = new VariableDefinition(moonTd);
                    var vState = new VariableDefinition(module.TypeSystem.Int32);
                    var vRot = new VariableDefinition(module.TypeSystem.Single);
                    var vTarget = new VariableDefinition(module.TypeSystem.Single);
                    var vTr = new VariableDefinition(fMMoon.FieldType);
                    foreach (var v in new[] { vMoons, vPos, vI, vAllSolved, vAnyMoving, vMoon, vState, vRot, vTarget, vTr })
                        rmUpd.Body.Variables.Add(v);

                    ILProcessor il = rmUpd.Body.GetILProcessor();
                    Instruction retEnd = il.Create(OpCodes.Ret);
                    Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
                    Instruction loopBody = il.Create(OpCodes.Ldloc, vMoons);
                    Instruction markUnsolvedNext = il.Create(OpCodes.Ldc_I4_0);
                    Instruction loopNext = il.Create(OpCodes.Ldloc, vI);
                    Instruction afterLoop = il.Create(OpCodes.Ldarg_0);
                    Instruction doMove = il.Create(OpCodes.Ldloc, vRot);

                    // if (moons == null || positions == null || positions.Length == 0) return;
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fMoons);
                    il.Emit(OpCodes.Stloc, vMoons);
                    il.Emit(OpCodes.Ldloc, vMoons);
                    il.Emit(OpCodes.Brfalse, retEnd);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fPos);
                    il.Emit(OpCodes.Stloc, vPos);
                    il.Emit(OpCodes.Ldloc, vPos);
                    il.Emit(OpCodes.Brfalse, retEnd);
                    il.Emit(OpCodes.Ldloc, vPos);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ble, retEnd);

                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vI);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Stloc, vAllSolved);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stloc, vAnyMoving);
                    il.Emit(OpCodes.Br, loopCond);

                    // Moon m = moons[i]; if (m == null) { allSolved = false; continue; }
                    il.Append(loopBody);
                    il.Emit(OpCodes.Ldloc, vI);
                    il.Emit(OpCodes.Ldelem_Ref);
                    il.Emit(OpCodes.Stloc, vMoon);
                    il.Emit(OpCodes.Ldloc, vMoon);
                    il.Emit(OpCodes.Brfalse, markUnsolvedNext);

                    // int st = m.State; if ((uint)st >= (uint)positions.Length) { allSolved = false; continue; }
                    il.Emit(OpCodes.Ldloc, vMoon);
                    il.Emit(OpCodes.Ldfld, fMState);
                    il.Emit(OpCodes.Stloc, vState);
                    il.Emit(OpCodes.Ldloc, vState);
                    il.Emit(OpCodes.Ldloc, vPos);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Bge_Un, markUnsolvedNext);

                    il.Emit(OpCodes.Ldloc, vMoon);
                    il.Emit(OpCodes.Ldfld, fMRot);
                    il.Emit(OpCodes.Stloc, vRot);
                    il.Emit(OpCodes.Ldloc, vPos);
                    il.Emit(OpCodes.Ldloc, vState);
                    il.Emit(OpCodes.Ldelem_R4);
                    il.Emit(OpCodes.Stloc, vTarget);

                    // if (Math.Abs(rot - target) > 0.1f) goto doMove;
                    il.Emit(OpCodes.Ldloc, vRot);
                    il.Emit(OpCodes.Ldloc, vTarget);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Call, mAbs);
                    il.Emit(OpCodes.Ldc_R4, 0.1f);
                    il.Emit(OpCodes.Bgt, doMove);

                    // else if (m.Pos != m.DesiredPos) allSolved = false;
                    il.Emit(OpCodes.Ldloc, vMoon);
                    il.Emit(OpCodes.Ldfld, fMPos);
                    il.Emit(OpCodes.Ldloc, vMoon);
                    il.Emit(OpCodes.Ldfld, fMDes);
                    il.Emit(OpCodes.Bne_Un, markUnsolvedNext);
                    il.Emit(OpCodes.Br, loopNext);

                    // doMove:
                    il.Append(doMove);
                    il.Emit(OpCodes.Ldloc, vTarget);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSpeed);
                    il.Emit(OpCodes.Call, mDt);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Call, mMta);
                    il.Emit(OpCodes.Stloc, vRot);
                    il.Emit(OpCodes.Ldloc, vMoon);
                    il.Emit(OpCodes.Ldloc, vRot);
                    il.Emit(OpCodes.Stfld, fMRot);

                    Action<FieldDefinition, bool> emitRotTr = (trField, doubleAngle) =>
                    {
                        Instruction skipTr = il.Create(OpCodes.Nop);
                        il.Emit(OpCodes.Ldloc, vMoon);
                        il.Emit(OpCodes.Ldfld, trField);
                        il.Emit(OpCodes.Stloc, vTr);
                        il.Emit(OpCodes.Ldloc, vTr);
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Call, uObjNeq);
                        il.Emit(OpCodes.Brfalse, skipTr);
                        il.Emit(OpCodes.Ldloc, vTr);
                        il.Emit(OpCodes.Ldc_R4, 0f);
                        il.Emit(OpCodes.Ldloc, vRot);
                        if (doubleAngle) { il.Emit(OpCodes.Ldloc, vRot); il.Emit(OpCodes.Add); }
                        il.Emit(OpCodes.Ldc_R4, 0f);
                        il.Emit(OpCodes.Call, mEuler);
                        il.Emit(OpCodes.Callvirt, mSetLocRot);
                        il.Append(skipTr);
                    };
                    emitRotTr(fMMoon, false);
                    emitRotTr(fMTiny, false);
                    emitRotTr(fMRing, true);

                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Stloc, vAnyMoving);

                    il.Append(markUnsolvedNext);
                    il.Emit(OpCodes.Stloc, vAllSolved);

                    il.Append(loopNext);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, vI);

                    il.Append(loopCond);
                    il.Emit(OpCodes.Ldloc, vMoons);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Blt, loopBody);

                    // busy = allSolved || anyMoving;
                    il.Append(afterLoop);
                    il.Emit(OpCodes.Ldloc, vAllSolved);
                    il.Emit(OpCodes.Ldloc, vAnyMoving);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stfld, fBusy);

                    // if (allSolved && !finished) { finished = true; if (onSolved != null) onSolved.Invoke(); }
                    il.Emit(OpCodes.Ldloc, vAllSolved);
                    il.Emit(OpCodes.Brfalse, retEnd);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fFin);
                    il.Emit(OpCodes.Brtrue, retEnd);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Stfld, fFin);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSolved);
                    il.Emit(OpCodes.Brfalse, retEnd);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSolved);
                    il.Emit(OpCodes.Callvirt, mInvoke);

                    il.Append(retEnd);
                    changed.Add(rmUpd);
                    n++;
                }
            }
            if (rmSet != null && fPos != null)
            {
                Repairs.Cleanup.LongBranches(rmSet.Body);
                Instruction first = rmSet.Body.Instructions[0];
                ILProcessor il = rmSet.Body.GetILProcessor();
                Instruction doRet = il.Create(OpCodes.Ret);
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, doRet));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fPos));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, doRet));
                il.InsertBefore(first, il.Create(OpCodes.Br, first));
                il.InsertBefore(first, doRet);
                changed.Add(rmSet);
                n++;
            }
        }

        if (n > 0) log.Add(Tag + " repaired MainMenu/PEN_Wreck gameplay & post-FX gaps (" + n + " methods)");
        return n;
    }

    static int RepairAimIkAndVlbGaps(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        int n = 0;
        AssemblyNameReference coreAsm = module.AssemblyReferences.FirstOrDefault(r => r.Name == "UnityEngine.CoreModule");
        if (coreAsm == null) return 0;

        var mathfType = new TypeReference("UnityEngine", "Mathf", module, coreAsm);
        var mathfSin = new MethodReference("Sin", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfSin.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var mathfCos = new MethodReference("Cos", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfCos.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var mathfTan = new MethodReference("Tan", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfTan.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var mathfAtan2 = new MethodReference("Atan2", module.TypeSystem.Single, mathfType) { HasThis = false };
        mathfAtan2.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        mathfAtan2.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreAsm) { IsValueType = true };
        var vec3X = new FieldReference("x", module.TypeSystem.Single, vec3Type);

        // 1. RootMotion.FinalIK.IKSolverAim::GetClampedIKPosition():
        //    replace __native_0x180256030 in clampSmoothing loop with `v11 = Mathf.Sin(v11 * 1.57079637f);`
        TypeDefinition aimTd = module.GetType("RootMotion.FinalIK.IKSolverAim");
        if (aimTd != null)
        {
            MethodDefinition mClamp = aimTd.Methods.FirstOrDefault(m => m.Name == "GetClampedIKPosition" && m.HasBody);
            if (mClamp != null && mClamp.Body.Variables.Count > 11)
            {
                MethodBody body = mClamp.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();
                VariableDefinition vIn = body.Variables[4];
                VariableDefinition vOut = body.Variables[11];
                if (vIn.VariableType.FullName == "System.Single" && vOut.VariableType.FullName == "System.Single")
                {
                    bool patched = false;
                    for (int i = 6; i + 1 < insns.Count; i++)
                    {
                        if (insns[i].OpCode != OpCodes.Ldstr) continue;
                        string s = insns[i].Operand as string;
                        if (s == null || !s.Contains("__native_0x180256030")) continue;
                        // Initialize vOut = vIn right before the loop head (at [i-6], after clampSmoothing > 0 check).
                        Instruction loopInitAnchor = insns[i - 6];
                        il.InsertBefore(loopInitAnchor, il.Create(OpCodes.Ldloc, vIn));
                        il.InsertBefore(loopInitAnchor, il.Create(OpCodes.Stloc, vOut));
                        // Re-locate __native after inserting 2 instructions (now at i+2)
                        int hit = i + 2;
                        Instruction anchor = insns[hit];
                        insns[hit].OpCode = OpCodes.Nop; insns[hit].Operand = null;
                        insns[hit + 1].OpCode = OpCodes.Nop; insns[hit + 1].Operand = null;
                        Instruction cur = anchor;
                        foreach (Instruction ins in new[]
                        {
                            il.Create(OpCodes.Ldloc, vOut),
                            il.Create(OpCodes.Ldc_R4, 1.57079637f),
                            il.Create(OpCodes.Mul),
                            il.Create(OpCodes.Call, mathfSin),
                            il.Create(OpCodes.Stloc, vOut),
                        })
                        {
                            il.InsertAfter(cur, ins);
                            cur = ins;
                        }
                        ClearRewindNote(body);
                        changed.Add(mClamp);
                        n++;
                        patched = true;
                        break;
                    }
                    if (!patched) errors.Add(Tag + ": could not patch IKSolverAim::GetClampedIKPosition");
                }
            }

            // 2. RootMotion.FinalIK.IKSolverAim::RotateToTarget(Vector3, Bone, float):
            //    replace 2x __native_0x180258308 (Mathf.Atan2) in the XY branch.
            MethodDefinition mRot = aimTd.Methods.FirstOrDefault(m => m.Name == "RotateToTarget" && m.HasBody && m.Parameters.Count == 3);
            if (mRot != null && mRot.Body.Variables.Count > 66)
            {
                MethodBody body = mRot.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();
                VariableDefinition vAx = body.Variables[62];
                VariableDefinition vAy = body.Variables[63];
                VariableDefinition vPos = body.Variables[64];
                VariableDefinition vTy = body.Variables[65];
                VariableDefinition vPy = body.Variables[66];
                if (vAx.VariableType.FullName == "System.Single" && vAy.VariableType.FullName == "System.Single" &&
                    vPos.VariableType.FullName == "UnityEngine.Vector3" &&
                    vTy.VariableType.FullName == "System.Single" && vPy.VariableType.FullName == "System.Single")
                {
                    bool patched = false;
                    for (int i = 0; i + 16 < insns.Count; i++)
                    {
                        if (insns[i].OpCode != OpCodes.Ldstr) continue;
                        string s = insns[i].Operand as string;
                        if (s == null || !s.Contains("__native_0x180258308")) continue;
                        if (insns[i + 4].OpCode != OpCodes.Ldstr || (string)insns[i + 4].Operand != "__undefined()") continue;
                        if (insns[i + 11].OpCode != OpCodes.Ldstr || (string)insns[i + 11].Operand != "__undefined()") continue;

                        // Nop the two Effect calls [i..i+3]
                        for (int k = 0; k <= 3; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                        // Replace 2nd __undefined() first [i+11..i+15] with Mathf.Atan2(vAx, vAy)
                        Instruction a2 = insns[i + 11];
                        for (int k = 11; k <= 15; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                        Instruction cur2 = a2;
                        foreach (Instruction ins in new[]
                        {
                            il.Create(OpCodes.Ldloc, vAx),
                            il.Create(OpCodes.Ldloc, vAy),
                            il.Create(OpCodes.Call, mathfAtan2),
                        })
                        {
                            il.InsertAfter(cur2, ins);
                            cur2 = ins;
                        }
                        // Replace 1st __undefined() [i+4..i+8] with Mathf.Atan2(targetPosition.x - vPos.x, vTy - vPy)
                        Instruction a1 = insns[i + 4];
                        for (int k = 4; k <= 8; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                        Instruction cur1 = a1;
                        foreach (Instruction ins in new[]
                        {
                            il.Create(OpCodes.Ldarga, mRot.Parameters[0]),
                            il.Create(OpCodes.Ldfld, vec3X),
                            il.Create(OpCodes.Ldloca, vPos),
                            il.Create(OpCodes.Ldfld, vec3X),
                            il.Create(OpCodes.Sub),
                            il.Create(OpCodes.Ldloc, vTy),
                            il.Create(OpCodes.Ldloc, vPy),
                            il.Create(OpCodes.Sub),
                            il.Create(OpCodes.Call, mathfAtan2),
                        })
                        {
                            il.InsertAfter(cur1, ins);
                            cur1 = ins;
                        }
                        ClearRewindNote(body);
                        changed.Add(mRot);
                        n++;
                        patched = true;
                        break;
                    }
                    if (!patched) errors.Add(Tag + ": could not patch IKSolverAim::RotateToTarget");
                }
            }
        }

        // 2b. RootMotion.FinalIK.IKSolverLookAt::OnInitiate():
        //     Rewind dropped Transform::get_position() return buffer (pop + __load8(__undefined()) +
        //     __load4((__undefined() + 8L))), causing LookAtIK.Start/LateUpdate to throw
        //     NotSupportedException in LOV_Reeducation (Aula). Restore `IKPosition = bonePos + root.forward * 3f`.
        // 2c. RootMotion.FinalIK.IKSolverLookAt::GetForwards(...):
        //     replace __native_0x180256030 in clampSmoothing loop with `v9 = Mathf.Sin(v9 * 1.57079637f);`
        TypeDefinition lookTd = module.GetType("RootMotion.FinalIK.IKSolverLookAt");
        if (lookTd != null)
        {
            MethodDefinition mInit = lookTd.Methods.FirstOrDefault(
                m => m.Name == "OnInitiate" && m.HasBody && m.Parameters.Count == 0);
            if (mInit != null)
            {
                MethodBody body = mInit.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();

                int getPosIdx = -1;
                int stIkIdx = -1;
                FieldReference fRoot = null;
                FieldReference fIkPos = null;
                MethodReference mGetFwd = null;
                MethodReference vec3Ctor = null;
                FieldReference vec3XRef = null;
                FieldReference vec3YRef = null;
                FieldReference vec3ZRef = null;

                for (int i = 0; i + 6 < insns.Count; i++)
                {
                    var mr = insns[i].Operand as MethodReference;
                    if (mr != null && mr.DeclaringType.FullName == "UnityEngine.Transform" &&
                        mr.Name == "get_position" && mr.Parameters.Count == 0 &&
                        insns[i + 1].OpCode == OpCodes.Pop &&
                        insns[i + 2].OpCode == OpCodes.Ldstr &&
                        (string)insns[i + 2].Operand == "__load8(__undefined())" &&
                        insns[i + 5].OpCode == OpCodes.Ldstr &&
                        (string)insns[i + 5].Operand == "__load4((__undefined() + 8L))")
                    {
                        getPosIdx = i;
                        for (int j = i + 6; j < insns.Count; j++)
                        {
                            var fr = insns[j].Operand as FieldReference;
                            var mr2 = insns[j].Operand as MethodReference;
                            if (fr != null && fr.Name == "root" && fr.DeclaringType.FullName == "RootMotion.FinalIK.IKSolver")
                                fRoot = fr;
                            else if (mr2 != null && mr2.Name == "get_forward" && mr2.DeclaringType.FullName == "UnityEngine.Transform")
                                mGetFwd = mr2;
                            else if (fr != null && fr.DeclaringType.FullName == "UnityEngine.Vector3")
                            {
                                if (fr.Name == "x") vec3XRef = fr;
                                else if (fr.Name == "y") vec3YRef = fr;
                                else if (fr.Name == "z") vec3ZRef = fr;
                            }
                            else if (mr2 != null && mr2.Name == ".ctor" && mr2.DeclaringType.FullName == "UnityEngine.Vector3" &&
                                     mr2.Parameters.Count == 3)
                                vec3Ctor = mr2;
                            else if (insns[j].OpCode == OpCodes.Stfld && fr != null &&
                                     fr.Name == "IKPosition" && fr.DeclaringType.FullName == "RootMotion.FinalIK.IKSolver")
                            {
                                fIkPos = fr;
                                stIkIdx = j;
                                break;
                            }
                        }
                        break;
                    }
                }

                bool innerBranch = false;
                if (getPosIdx >= 0 && stIkIdx > getPosIdx)
                {
                    var span = new HashSet<Instruction>();
                    for (int k = getPosIdx + 1; k <= stIkIdx; k++) span.Add(insns[k]);
                    foreach (Instruction ins in insns)
                    {
                        var tgt = ins.Operand as Instruction;
                        if (tgt != null && span.Contains(tgt)) { innerBranch = true; break; }
                        var tgts = ins.Operand as Instruction[];
                        if (tgts != null && tgts.Any(span.Contains)) { innerBranch = true; break; }
                    }
                }

                if (getPosIdx >= 0 && stIkIdx > getPosIdx && !innerBranch &&
                    fRoot != null && fIkPos != null && mGetFwd != null && vec3Ctor != null &&
                    vec3XRef != null && vec3YRef != null && vec3ZRef != null)
                {
                    var vBonePos = new VariableDefinition(vec3Ctor.DeclaringType);
                    var vRootFwd = new VariableDefinition(vec3Ctor.DeclaringType);
                    body.Variables.Add(vBonePos);
                    body.Variables.Add(vRootFwd);

                    Instruction anchor = insns[getPosIdx];
                    for (int k = getPosIdx + 1; k <= stIkIdx; k++)
                    {
                        insns[k].OpCode = OpCodes.Nop;
                        insns[k].Operand = null;
                    }
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Stloc, vBonePos),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fRoot),
                        il.Create(OpCodes.Callvirt, mGetFwd),
                        il.Create(OpCodes.Stloc, vRootFwd),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldloca, vRootFwd),
                        il.Create(OpCodes.Ldfld, vec3XRef),
                        il.Create(OpCodes.Ldc_R4, 3.0f),
                        il.Create(OpCodes.Mul),
                        il.Create(OpCodes.Ldloca, vBonePos),
                        il.Create(OpCodes.Ldfld, vec3XRef),
                        il.Create(OpCodes.Add),
                        il.Create(OpCodes.Ldloca, vRootFwd),
                        il.Create(OpCodes.Ldfld, vec3YRef),
                        il.Create(OpCodes.Ldc_R4, 3.0f),
                        il.Create(OpCodes.Mul),
                        il.Create(OpCodes.Ldloca, vBonePos),
                        il.Create(OpCodes.Ldfld, vec3YRef),
                        il.Create(OpCodes.Add),
                        il.Create(OpCodes.Ldloca, vRootFwd),
                        il.Create(OpCodes.Ldfld, vec3ZRef),
                        il.Create(OpCodes.Ldc_R4, 3.0f),
                        il.Create(OpCodes.Mul),
                        il.Create(OpCodes.Ldloca, vBonePos),
                        il.Create(OpCodes.Ldfld, vec3ZRef),
                        il.Create(OpCodes.Add),
                        il.Create(OpCodes.Newobj, vec3Ctor),
                        il.Create(OpCodes.Stfld, fIkPos),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    ClearRewindNote(body);
                    changed.Add(mInit);
                    n++;
                }
                else
                {
                    errors.Add(Tag + ": could not patch IKSolverLookAt::OnInitiate");
                }
            }
            else
            {
                errors.Add(Tag + ": missing IKSolverLookAt::OnInitiate");
            }

            MethodDefinition mFwd = lookTd.Methods.FirstOrDefault(
                m => m.Name == "GetForwards" && m.HasBody && m.Parameters.Count == 5);
            if (mFwd != null && mFwd.Body.Variables.Count > 9)
            {
                MethodBody body = mFwd.Body;
                Repairs.Cleanup.LongBranches(body);
                var insns = body.Instructions;
                ILProcessor il = body.GetILProcessor();
                VariableDefinition vIn = body.Variables[2];
                VariableDefinition vOut = body.Variables[9];
                bool patched = false;
                if (vIn.VariableType.FullName == "System.Single" && vOut.VariableType.FullName == "System.Single")
                {
                    for (int i = 0; i + 1 < insns.Count; i++)
                    {
                        if (insns[i].OpCode != OpCodes.Ldstr) continue;
                        string s = insns[i].Operand as string;
                        if (s == null || !s.Contains("__native_0x180256030")) continue;
                        var effMr = insns[i + 1].Operand as MethodReference;
                        if (effMr == null || effMr.DeclaringType.FullName != "__Rewind" || effMr.Name != "Effect")
                            continue;

                        // Locate the `clampSmoothing <= 0` skip branch preceding the loop header.
                        int skipIdx = -1;
                        for (int k = i - 1; k >= 0 && k >= i - 16; k--)
                        {
                            if (insns[k].OpCode == OpCodes.Brtrue)
                            {
                                skipIdx = k;
                                break;
                            }
                        }
                        if (skipIdx < 0) break;

                        Instruction skipTarget = insns[skipIdx].Operand as Instruction;
                        // Sanity check: the skip branch target initializes vOut = vIn (`nop; ldloc.2; stloc.s V_9`).
                        int tgtIdx = skipTarget != null ? insns.IndexOf(skipTarget) : -1;
                        if (tgtIdx < 0 || tgtIdx + 2 >= insns.Count ||
                            !(insns[tgtIdx + 1].OpCode == OpCodes.Ldloc_2 ||
                              (insns[tgtIdx + 1].OpCode == OpCodes.Ldloc && insns[tgtIdx + 1].Operand == vIn) ||
                              (insns[tgtIdx + 1].OpCode == OpCodes.Ldloc_S && insns[tgtIdx + 1].Operand == vIn)) ||
                            !((insns[tgtIdx + 2].OpCode == OpCodes.Stloc || insns[tgtIdx + 2].OpCode == OpCodes.Stloc_S) &&
                              insns[tgtIdx + 2].Operand == vOut))
                            break;

                        // Initialize vOut = vIn right after the skip branch (before the loop back-edge target).
                        Instruction initAnchor = insns[skipIdx + 1];
                        il.InsertBefore(initAnchor, il.Create(OpCodes.Ldloc, vIn));
                        il.InsertBefore(initAnchor, il.Create(OpCodes.Stloc, vOut));

                        // Replace `__native_0x180256030` Effect (shifted by +2) with Mathf.Sin(vOut * PI/2).
                        int hit = i + 2;
                        Instruction anchor = insns[hit];
                        insns[hit].OpCode = OpCodes.Nop; insns[hit].Operand = null;
                        insns[hit + 1].OpCode = OpCodes.Nop; insns[hit + 1].Operand = null;
                        Instruction cur = anchor;
                        foreach (Instruction ins in new[]
                        {
                            il.Create(OpCodes.Ldloc, vOut),
                            il.Create(OpCodes.Ldc_R4, 1.57079637f),
                            il.Create(OpCodes.Mul),
                            il.Create(OpCodes.Call, mathfSin),
                            il.Create(OpCodes.Stloc, vOut),
                        })
                        {
                            il.InsertAfter(cur, ins);
                            cur = ins;
                        }
                        ClearRewindNote(body);
                        changed.Add(mFwd);
                        n++;
                        patched = true;
                        break;
                    }
                }
                if (!patched) errors.Add(Tag + ": could not patch IKSolverLookAt::GetForwards");
            }
            else
            {
                errors.Add(Tag + ": missing IKSolverLookAt::GetForwards");
            }
        }

        // 3. VLB.BeamGeometry::UpdateMaterialAndBounds(): replace 0x180257270 (Cos) & 0x180256030 (Sin) on V_5
        TypeDefinition bgTd = module.GetType("VLB.BeamGeometry");
        MethodDefinition mUmb = bgTd != null ? bgTd.Methods.FirstOrDefault(m => m.Name == "UpdateMaterialAndBounds" && m.HasBody) : null;
        if (mUmb != null && mUmb.Body.Variables.Count > 5 && mUmb.Body.Variables[5].VariableType.FullName == "System.Single")
        {
            MethodBody body = mUmb.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            VariableDefinition vHalfRad = body.Variables[5];
            bool patched = false;
            for (int i = 0; i + 17 < insns.Count; i++)
            {
                if (insns[i].OpCode != OpCodes.Ldstr) continue;
                string s = insns[i].Operand as string;
                if (s == null || !s.Contains("__native_0x180257270")) continue;
                if (insns[i + 4].OpCode != OpCodes.Ldstr || (string)insns[i + 4].Operand != "__undefined()") continue;
                if (insns[i + 10].OpCode != OpCodes.Ldstr || (string)insns[i + 10].Operand != "__undefined()") continue;

                // [i..i+3] Effect(Cos), Effect(Sin); [i+4..i+9] Cos undefined (6 insns); [i+10..i+17] Sin undefined (8 insns)
                Instruction anchor = insns[i];
                for (int k = 0; k <= 17; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                Instruction cur = anchor;
                foreach (Instruction ins in new[]
                {
                    il.Create(OpCodes.Ldloc, vHalfRad),
                    il.Create(OpCodes.Call, mathfCos),
                    il.Create(OpCodes.Ldloc, vHalfRad),
                    il.Create(OpCodes.Call, mathfSin),
                })
                {
                    il.InsertAfter(cur, ins);
                    cur = ins;
                }
                ClearRewindNote(body);
                changed.Add(mUmb);
                n++;
                patched = true;
                break;
            }
            if (!patched) errors.Add(Tag + ": could not patch VLB.BeamGeometry::UpdateMaterialAndBounds");
        }

        // 4. VLB.MeshGenerator::GenerateConeZ_Radius(...): replace 2x (Cos, Sin) pairs on V_46 and V_61
        TypeDefinition mgTd = module.GetType("VLB.MeshGenerator");
        MethodDefinition mGen = mgTd != null ? mgTd.Methods.FirstOrDefault(m => m.Name == "GenerateConeZ_Radius" && m.HasBody) : null;
        if (mGen != null && mGen.Body.Variables.Count > 61 &&
            mGen.Body.Variables[46].VariableType.FullName == "System.Single" &&
            mGen.Body.Variables[61].VariableType.FullName == "System.Single")
        {
            MethodBody body = mGen.Body;
            Repairs.Cleanup.LongBranches(body);
            var insns = body.Instructions;
            ILProcessor il = body.GetILProcessor();
            VariableDefinition[] angleVars = new[] { body.Variables[46], body.Variables[61] };
            int undefIdx = 0;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (insns[i].OpCode != OpCodes.Ldstr) continue;
                string s = insns[i].Operand as string;
                if (s != null && (s.Contains("__native_0x180257270") || s.Contains("__native_0x180256030")))
                {
                    insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                    insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                }
                else if (s == "__undefined()" && undefIdx < 4 && i + 4 < insns.Count)
                {
                    VariableDefinition vAng = angleVars[undefIdx / 2];
                    MethodReference fn = (undefIdx % 2 == 0) ? mathfCos : mathfSin;
                    Instruction anchor = insns[i];
                    for (int k = 0; k <= 4; k++) { insns[i + k].OpCode = OpCodes.Nop; insns[i + k].Operand = null; }
                    Instruction cur = anchor;
                    foreach (Instruction ins in new[]
                    {
                        il.Create(OpCodes.Ldloc, vAng),
                        il.Create(OpCodes.Call, fn),
                    })
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    undefIdx++;
                }
            }
            if (undefIdx == 4) { ClearRewindNote(body); changed.Add(mGen); n++; }
            else errors.Add(Tag + ": VLB.MeshGenerator::GenerateConeZ_Radius expected 4 trig sites, fixed " + undefIdx);
        }

        // PackToFloat floors the scaled color channels before the existing
        // radix multiplications. Rect's constructor consumes r,g,b,a in order.
        var pack = FindBody(module.GetType("VLB.Utils"), "PackToFloat", "VLB.Utils", errors);
        var floor = new MethodReference("Floor", module.TypeSystem.Single, mathfType);
        floor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        string[] channels = { "r", "g", "b", "a" };
        if (pack == null || pack.Body.Variables.Count == 0 || pack.Parameters.Count == 0 ||
            pack.Body.Variables[0].VariableType.FullName != "UnityEngine.Color" ||
            pack.Parameters[0].ParameterType.FullName != "UnityEngine.Color")
            errors.Add(Tag + ": expected Color local and parameter 0 in VLB.Utils.PackToFloat");
        else
            n += RepairNativeFloats(pack, Enumerable.Repeat("0x180257770", 4).ToArray(), 4, i => new[] {
                Instruction.Create(OpCodes.Ldloca, pack.Body.Variables[0]),
                Instruction.Create(OpCodes.Ldfld, new FieldReference(channels[i], module.TypeSystem.Single, pack.Parameters[0].ParameterType)),
                Instruction.Create(OpCodes.Call, floor)
            }, changed, errors);

        // 5. VLB.VolumetricLightBeam getters called during Start() -> GenerateGeometry() -> UpdateMaterialAndBounds()
        TypeDefinition vlbTd = module.GetType("VLB.VolumetricLightBeam");
        if (vlbTd != null)
        {
            FieldDefinition fSpot = vlbTd.Fields.FirstOrDefault(f => f.Name == "spotAngle");
            FieldDefinition fFadeEnd = vlbTd.Fields.FirstOrDefault(f => f.Name == "fadeEnd");
            FieldDefinition fRadStart = vlbTd.Fields.FirstOrDefault(f => f.Name == "coneRadiusStart");
            if (fSpot != null && fFadeEnd != null && fRadStart != null)
            {
                // SetParticleProperties needs the half-angle in radians here.
                // Its recovered tail performs the degree conversion and scaling.
                var dust = FindBody(module.GetType("VLB.VolumetricDustParticles"), "SetParticleProperties", "VLB.VolumetricDustParticles", errors);
                if (dust == null || dust.Body.Variables.Count <= 32 ||
                    dust.Body.Variables[31].VariableType.FullName != "VLB.VolumetricLightBeam" ||
                    dust.Body.Variables[32].VariableType.MetadataType != MetadataType.Single)
                    errors.Add(Tag + ": expected beam and float locals 31 and 32 in VLB.VolumetricDustParticles.SetParticleProperties");
                else
                {
                    var master = dust.Body.Variables[31];
                    var fade = dust.Body.Variables[32];
                    n += RepairNativeFloats(dust, new[] { "0x180257B20", "0x180258308" }, 1, i => new[] {
                        Instruction.Create(OpCodes.Ldloc, master), Instruction.Create(OpCodes.Ldfld, fSpot),
                        Instruction.Create(OpCodes.Ldc_R4, 0.0174532924f), Instruction.Create(OpCodes.Mul),
                        Instruction.Create(OpCodes.Ldc_R4, 0.5f), Instruction.Create(OpCodes.Mul),
                        Instruction.Create(OpCodes.Call, mathfTan), Instruction.Create(OpCodes.Ldloc, fade),
                        Instruction.Create(OpCodes.Mul), Instruction.Create(OpCodes.Ldloc, master),
                        Instruction.Create(OpCodes.Ldfld, fRadStart), Instruction.Create(OpCodes.Sub),
                        Instruction.Create(OpCodes.Ldloc, fade), Instruction.Create(OpCodes.Call, mathfAtan2)
                    }, changed, errors);
                }

                // get_coneRadiusEnd(): return fadeEnd * Mathf.Tan(spotAngle * 0.0174532924f * 0.5f);
                MethodDefinition mRadEnd = vlbTd.Methods.FirstOrDefault(m => m.Name == "get_coneRadiusEnd" && m.HasBody);
                if (mRadEnd != null)
                {
                    mRadEnd.Body = new MethodBody(mRadEnd) { InitLocals = true };
                    ILProcessor il = mRadEnd.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSpot);
                    il.Emit(OpCodes.Ldc_R4, 0.0087266462f);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Call, mathfTan);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fFadeEnd);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Ret);
                    changed.Add(mRadEnd);
                    n++;
                }

                // get_coneAngle(): return Mathf.Atan2(fadeEnd * Tan(spotAngle*Deg2Rad*0.5f) - coneRadiusStart, fadeEnd) * Rad2Deg * 2f;
                MethodDefinition mConeAng = vlbTd.Methods.FirstOrDefault(m => m.Name == "get_coneAngle" && m.HasBody);
                if (mConeAng != null)
                {
                    mConeAng.Body = new MethodBody(mConeAng) { InitLocals = true };
                    ILProcessor il = mConeAng.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSpot);
                    il.Emit(OpCodes.Ldc_R4, 0.0087266462f);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Call, mathfTan);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fFadeEnd);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fRadStart);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fFadeEnd);
                    il.Emit(OpCodes.Call, mathfAtan2);
                    il.Emit(OpCodes.Ldc_R4, 114.59156f);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Ret);
                    changed.Add(mConeAng);
                    n++;
                }

                // get_coneApexOffsetZ(): ratio = coneRadiusStart / (fadeEnd * Tan(...)); return ratio == 1f ? float.MaxValue : (fadeEnd * ratio) / (1f - ratio);
                MethodDefinition mApex = vlbTd.Methods.FirstOrDefault(m => m.Name == "get_coneApexOffsetZ" && m.HasBody);
                if (mApex != null)
                {
                    mApex.Body = new MethodBody(mApex) { InitLocals = true };
                    var vFade = new VariableDefinition(module.TypeSystem.Single);
                    var vRatio = new VariableDefinition(module.TypeSystem.Single);
                    mApex.Body.Variables.Add(vFade);
                    mApex.Body.Variables.Add(vRatio);
                    ILProcessor il = mApex.Body.GetILProcessor();
                    Instruction notOne = il.Create(OpCodes.Ldloc, vFade);

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fFadeEnd);
                    il.Emit(OpCodes.Stloc, vFade);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fRadStart);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSpot);
                    il.Emit(OpCodes.Ldc_R4, 0.0087266462f);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Call, mathfTan);
                    il.Emit(OpCodes.Ldloc, vFade);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Div);
                    il.Emit(OpCodes.Stloc, vRatio);

                    il.Emit(OpCodes.Ldloc, vRatio);
                    il.Emit(OpCodes.Ldc_R4, 1f);
                    il.Emit(OpCodes.Bne_Un, notOne);
                    il.Emit(OpCodes.Ldc_R4, float.MaxValue);
                    il.Emit(OpCodes.Ret);

                    il.Append(notOne);
                    il.Emit(OpCodes.Ldloc, vRatio);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Ldc_R4, 1f);
                    il.Emit(OpCodes.Ldloc, vRatio);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Div);
                    il.Emit(OpCodes.Ret);
                    changed.Add(mApex);
                    n++;
                }

                // get_coneVolume(): frustum volume (PI/3)*h*(r0*r0 + r0*r1 + r1*r1)
                MethodDefinition mVol = vlbTd.Methods.FirstOrDefault(m => m.Name == "get_coneVolume" && m.HasBody);
                if (mVol != null)
                {
                    mVol.Body = new MethodBody(mVol) { InitLocals = true };
                    var vR0 = new VariableDefinition(module.TypeSystem.Single);
                    var vH = new VariableDefinition(module.TypeSystem.Single);
                    var vR1 = new VariableDefinition(module.TypeSystem.Single);
                    mVol.Body.Variables.Add(vR0);
                    mVol.Body.Variables.Add(vH);
                    mVol.Body.Variables.Add(vR1);
                    ILProcessor il = mVol.Body.GetILProcessor();

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fRadStart);
                    il.Emit(OpCodes.Stloc, vR0);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fFadeEnd);
                    il.Emit(OpCodes.Stloc, vH);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fSpot);
                    il.Emit(OpCodes.Ldc_R4, 0.0087266462f);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Call, mathfTan);
                    il.Emit(OpCodes.Ldloc, vH);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Stloc, vR1);

                    il.Emit(OpCodes.Ldloc, vR1);
                    il.Emit(OpCodes.Ldloc, vR0);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Ldloc, vR0);
                    il.Emit(OpCodes.Ldloc, vR0);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldloc, vR1);
                    il.Emit(OpCodes.Ldloc, vR1);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_R4, 1.04719758f);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Ldloc, vH);
                    il.Emit(OpCodes.Mul);
                    il.Emit(OpCodes.Ret);
                    changed.Add(mVol);
                    n++;
                }
            }
        }

        if (n > 0) log.Add(Tag + " repaired FinalIK AimIK & VLB trig gaps (" + n + " methods)");
        return n;
    }

    static int RepairPathfindingListPool(ModuleDefinition module, ISet<MethodDefinition> changed,
                                         List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.Util.ListPool`1");
        if (td == null) return 0;
        GenericParameter tp = td.GenericParameters[0];

        var listOpen = new TypeReference("System.Collections.Generic", "List`1", module, module.TypeSystem.CoreLibrary);
        listOpen.GenericParameters.Add(new GenericParameter("T", listOpen));
        var listInst = new GenericInstanceType(listOpen);
        listInst.GenericArguments.Add(tp);
        var listCtor0 = new MethodReference(".ctor", module.TypeSystem.Void, listInst) { HasThis = true };
        var listCtorCap = new MethodReference(".ctor", module.TypeSystem.Void, listInst) { HasThis = true };
        listCtorCap.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var listClear = new MethodReference("Clear", module.TypeSystem.Void, listInst) { HasThis = true };

        int n = 0;
        foreach (MethodDefinition m in td.Methods.Where(x => x.HasBody))
        {
            if (m.Name == ".cctor" || m.Name == "Clear" || m.Name == "Warmup")
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                m.Body.GetILProcessor().Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Claim" && m.Parameters.Count == 0)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Newobj, listCtor0);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Claim" && m.Parameters.Count == 1)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Newobj, listCtorCap);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Release" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.IsByReference)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                Instruction clearRef = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldind_Ref);
                il.Emit(OpCodes.Brfalse, clearRef);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldind_Ref);
                il.Emit(OpCodes.Callvirt, listClear);
                il.Append(clearRef);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Stind_Ref);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "Release" && m.Parameters.Count == 1 && !m.Parameters[0].ParameterType.IsByReference)
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                Instruction done = il.Create(OpCodes.Ret);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Brfalse, done);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, listClear);
                il.Append(done);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "GetSize")
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
            else if (m.Name == "FindCandidate")
            {
                m.Body = new MethodBody(m) { InitLocals = true };
                ILProcessor il = m.Body.GetILProcessor();
                il.Emit(OpCodes.Ldc_I4_M1);
                il.Emit(OpCodes.Ret);
                changed.Add(m);
                n++;
            }
        }
        if (n > 0) log.Add(Tag + " repaired Pathfinding.Util.ListPool`1 (" + n + " methods)");
        return n;
    }

    // Clean TextMeshPro mesh generator for TextMeshProUGUI::GenerateTextMesh() and TextMeshPro::GenerateTextMesh().
    // Replaces Rewind's ~790 unrecovered struct-array indexing gaps with a clean glyph-quad mesh builder using
    // TMP_FontAsset.characterDictionary, FaceInfo metrics, rich-text tag stripping, alignment, and Mesh upload.
    static int RepairTmpGenerateTextMesh(ModuleDefinition module, ISet<MethodDefinition> changed,
                                         List<string> log, List<string> errors)
    {
        TypeDefinition tmpText = module.GetType("TMPro.TMP_Text");
        TypeDefinition tmpUgui = module.GetType("TMPro.TextMeshProUGUI");
        TypeDefinition tmp3d = module.GetType("TMPro.TextMeshPro");
        TypeDefinition fontAssetTd = module.GetType("TMPro.TMP_FontAsset");
        TypeDefinition faceInfoTd = module.GetType("TMPro.FaceInfo");
        TypeDefinition textElemTd = module.GetType("TMPro.TMP_TextElement");
        TypeDefinition glyphTd = module.GetType("TMPro.TMP_Glyph");
        TypeDefinition textInfoTd = module.GetType("TMPro.TMP_TextInfo");
        TypeDefinition tmpAssetTd = module.GetType("TMPro.TMP_Asset");
        TypeDefinition tmpSettingsTd = module.GetType("TMPro.TMP_Settings");
        TypeDefinition shaderUtilsTd = module.GetType("TMPro.ShaderUtilities");
        if (tmpText == null || tmpUgui == null || tmp3d == null || fontAssetTd == null ||
            faceInfoTd == null || textElemTd == null || glyphTd == null || textInfoTd == null ||
            tmpAssetTd == null || tmpSettingsTd == null || shaderUtilsTd == null)
            return 0;

        FieldDefinition fText = tmpText.Fields.FirstOrDefault(f => f.Name == "m_text");
        var fontStyle = tmpText.Fields.Single(f => f.Name == "m_fontStyle");
        var styles = module.GetType("TMPro.FontStyles").Fields;
        int upperCase = (int)styles.Single(f => f.Name == "UpperCase").Constant;
        int lowerCase = (int)styles.Single(f => f.Name == "LowerCase").Constant;
        FieldDefinition fFontAsset = tmpText.Fields.FirstOrDefault(f => f.Name == "m_fontAsset");
        FieldDefinition fSharedMat = tmpText.Fields.Single(f => f.Name == "m_sharedMaterial");
        FieldDefinition fFontSize = tmpText.Fields.FirstOrDefault(f => f.Name == "m_fontSize");
        FieldDefinition fFontColor = tmpText.Fields.FirstOrDefault(f => f.Name == "m_fontColor");
        FieldDefinition fAlign = tmpText.Fields.FirstOrDefault(f => f.Name == "m_textAlignment");
        FieldDefinition fCharSpace = tmpText.Fields.Single(f => f.Name == "m_characterSpacing");
        var fLineSpace = tmpText.Fields.Single(f => f.Name == "m_lineSpacing");
        var fWordSpace = tmpText.Fields.Single(f => f.Name == "m_wordSpacing");
        var fiTab = faceInfoTd.Fields.Single(f => f.Name == "TabWidth");
        var tabSize = fontAssetTd.Fields.Single(f => f.Name == "tabSize");
        FieldDefinition fFallbackFonts = fontAssetTd.Fields.Single(f => f.Name == "fallbackFontAssets");
        FieldDefinition fAssetMat = tmpAssetTd.Fields.Single(f => f.Name == "material");
        FieldDefinition fIdMainTex = shaderUtilsTd.Fields.Single(f => f.Name == "ID_MainTex");
        FieldDefinition fWrap = tmpText.Fields.FirstOrDefault(f => f.Name == "m_enableWordWrapping");
        FieldDefinition fMargin = tmpText.Fields.FirstOrDefault(f => f.Name == "m_margin");
        FieldDefinition fMesh = tmpText.Fields.FirstOrDefault(f => f.Name == "m_mesh");
        FieldDefinition fHaveChanged = tmpText.Fields.FirstOrDefault(f => f.Name == "m_havePropertiesChanged");
        FieldDefinition fTextInfo = tmpText.Fields.FirstOrDefault(f => f.Name == "m_textInfo");
        var maxLines = tmpText.Fields.Single(f => f.Name == "m_maxVisibleLines");
        var maxChars = tmpText.Fields.Single(f => f.Name == "m_maxVisibleCharacters");
        MethodDefinition getRectTrans = tmpText.Methods.FirstOrDefault(m => m.Name == "get_rectTransform");
        MethodDefinition getCanvasRen = tmpUgui.Methods.FirstOrDefault(m => m.Name == "get_canvasRenderer");
        MethodDefinition getMatForRen = tmpUgui.Methods.Single(m => m.Name == "get_materialForRendering");
        MethodDefinition getMeshFilter = tmp3d.Methods.FirstOrDefault(m => m.Name == "get_meshFilter");
        MethodDefinition getRenderer = tmp3d.Methods.Single(m => m.Name == "get_renderer");
        MethodDefinition getCharDict = fontAssetTd.Methods.FirstOrDefault(m => m.Name == "get_characterDictionary");
        MethodDefinition getFaceInfo = fontAssetTd.Methods.FirstOrDefault(m => m.Name == "get_fontInfo");
        FieldDefinition fFontAssetType = fontAssetTd.Fields.FirstOrDefault(f => f.Name == "fontAssetType");
        MethodDefinition settingsGetInst = tmpSettingsTd.Methods.Single(m => m.Name == "get_instance");
        MethodDefinition settingsGetPath = tmpSettingsTd.Methods.Single(m => m.Name == "get_defaultFontAssetPath");
        MethodDefinition settingsGetFallbacks = tmpSettingsTd.Methods.Single(m => m.Name == "get_fallbackFontAssets");

        if (fText == null || fFontAsset == null || fFontSize == null || fFontColor == null ||
            fAlign == null || fMargin == null || fMesh == null || fHaveChanged == null ||
            getRectTrans == null || getCanvasRen == null || getMeshFilter == null ||
            getCharDict == null || getFaceInfo == null)
            return 0;

        // Core Unity types from existing field/method scopes
        IMetadataScope coreScope = fMesh.FieldType.Scope;
        var uObjType = new TypeReference("UnityEngine", "Object", module, coreScope);
        var uObjEq = new MethodReference("op_Equality", module.TypeSystem.Boolean, uObjType) { HasThis = false };
        uObjEq.Parameters.Add(new ParameterDefinition(uObjType));
        uObjEq.Parameters.Add(new ParameterDefinition(uObjType));
        var uObjNeq = new MethodReference("op_Inequality", module.TypeSystem.Boolean, uObjType) { HasThis = false };
        uObjNeq.Parameters.Add(new ParameterDefinition(uObjType));
        uObjNeq.Parameters.Add(new ParameterDefinition(uObjType));

        var meshType = fMesh.FieldType;
        var meshCtor = new MethodReference(".ctor", module.TypeSystem.Void, meshType) { HasThis = true };
        var meshClear = new MethodReference("Clear", module.TypeSystem.Void, meshType) { HasThis = true };
        var meshRecalc = new MethodReference("RecalculateBounds", module.TypeSystem.Void, meshType) { HasThis = true };

        var vec2Type = new TypeReference("UnityEngine", "Vector2", module, coreScope) { IsValueType = true };
        var vec2Ctor = new MethodReference(".ctor", module.TypeSystem.Void, vec2Type) { HasThis = true };
        vec2Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        vec2Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreScope) { IsValueType = true };
        var vec3Ctor = new MethodReference(".ctor", module.TypeSystem.Void, vec3Type) { HasThis = true };
        vec3Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        vec3Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        vec3Ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var vec4Type = fMargin.FieldType;
        var vec4X = new FieldReference("x", module.TypeSystem.Single, vec4Type);
        var vec4Y = new FieldReference("y", module.TypeSystem.Single, vec4Type);
        var vec4Z = new FieldReference("z", module.TypeSystem.Single, vec4Type);
        var vec4W = new FieldReference("w", module.TypeSystem.Single, vec4Type);

        var col32Type = new TypeReference("UnityEngine", "Color32", module, coreScope) { IsValueType = true };
        var colToCol32 = new MethodReference("op_Implicit", col32Type, col32Type) { HasThis = false };
        colToCol32.Parameters.Add(new ParameterDefinition(fFontColor.FieldType));

        var meshSetVerts = new MethodReference("set_vertices", module.TypeSystem.Void, meshType) { HasThis = true };
        meshSetVerts.Parameters.Add(new ParameterDefinition(new ArrayType(vec3Type)));
        var meshSetUv = new MethodReference("set_uv", module.TypeSystem.Void, meshType) { HasThis = true };
        meshSetUv.Parameters.Add(new ParameterDefinition(new ArrayType(vec2Type)));
        var meshSetUv2 = new MethodReference("set_uv2", module.TypeSystem.Void, meshType) { HasThis = true };
        meshSetUv2.Parameters.Add(new ParameterDefinition(new ArrayType(vec2Type)));
        var meshSetCols = new MethodReference("set_colors32", module.TypeSystem.Void, meshType) { HasThis = true };
        meshSetCols.Parameters.Add(new ParameterDefinition(new ArrayType(col32Type)));
        var meshSetTris = new MethodReference("set_triangles", module.TypeSystem.Void, meshType) { HasThis = true };
        meshSetTris.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Int32)));
        var meshSetSubMeshCount = new MethodReference("set_subMeshCount", module.TypeSystem.Void, meshType) { HasThis = true };
        meshSetSubMeshCount.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var meshSetTrisSub = new MethodReference("SetTriangles", module.TypeSystem.Void, meshType) { HasThis = true };
        meshSetTrisSub.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Int32)));
        meshSetTrisSub.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var matType = fSharedMat.FieldType;
        var matArrayType = new ArrayType(matType);
        var texType = new TypeReference("UnityEngine", "Texture", module, coreScope);
        var matGetTex = new MethodReference("GetTexture", texType, matType) { HasThis = true };
        matGetTex.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var sysTypeRef = new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary);
        var rthRef = new TypeReference("System", "RuntimeTypeHandle", module, module.TypeSystem.CoreLibrary) { IsValueType = true };
        var getTypeFromHandle = new MethodReference("GetTypeFromHandle", sysTypeRef, sysTypeRef) { HasThis = false };
        getTypeFromHandle.Parameters.Add(new ParameterDefinition(rthRef));
        var resourcesType = new TypeReference("UnityEngine", "Resources", module, coreScope);
        var resourcesLoad = new MethodReference("Load", uObjType, resourcesType) { HasThis = false };
        resourcesLoad.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        resourcesLoad.Parameters.Add(new ParameterDefinition(sysTypeRef));

        var rectType = new TypeReference("UnityEngine", "Rect", module, coreScope) { IsValueType = true };
        var rtGetRect = new MethodReference("get_rect", rectType, getRectTrans.ReturnType) { HasThis = true };
        var rectGetX = new MethodReference("get_x", module.TypeSystem.Single, rectType) { HasThis = true };
        var rectGetY = new MethodReference("get_y", module.TypeSystem.Single, rectType) { HasThis = true };
        var rectGetW = new MethodReference("get_width", module.TypeSystem.Single, rectType) { HasThis = true };
        var rectGetH = new MethodReference("get_height", module.TypeSystem.Single, rectType) { HasThis = true };

        var crSetMesh = new MethodReference("SetMesh", module.TypeSystem.Void, getCanvasRen.ReturnType) { HasThis = true };
        crSetMesh.Parameters.Add(new ParameterDefinition(meshType));
        var crSetMatCount = new MethodReference("set_materialCount", module.TypeSystem.Void, getCanvasRen.ReturnType) { HasThis = true };
        crSetMatCount.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var crSetMatIdx = new MethodReference("SetMaterial", module.TypeSystem.Void, getCanvasRen.ReturnType) { HasThis = true };
        crSetMatIdx.Parameters.Add(new ParameterDefinition(matType));
        crSetMatIdx.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var crSetMatTex = new MethodReference("SetMaterial", module.TypeSystem.Void, getCanvasRen.ReturnType) { HasThis = true };
        crSetMatTex.Parameters.Add(new ParameterDefinition(matType));
        crSetMatTex.Parameters.Add(new ParameterDefinition(texType));
        var crSetTex = new MethodReference("SetTexture", module.TypeSystem.Void, getCanvasRen.ReturnType) { HasThis = true };
        crSetTex.Parameters.Add(new ParameterDefinition(texType));
        var mfSetMesh = new MethodReference("set_sharedMesh", module.TypeSystem.Void, getMeshFilter.ReturnType) { HasThis = true };
        mfSetMesh.Parameters.Add(new ParameterDefinition(meshType));
        var renSetSharedMats = new MethodReference("set_sharedMaterials", module.TypeSystem.Void, getRenderer.ReturnType) { HasThis = true };
        renSetSharedMats.Parameters.Add(new ParameterDefinition(matArrayType));

        // Dictionary<int, TMP_Glyph>.TryGetValue and Dictionary<string, TMP_FontAsset>
        var dictGit = (GenericInstanceType)getCharDict.ReturnType;
        while (dictGit.ElementType.GenericParameters.Count < 2)
            dictGit.ElementType.GenericParameters.Add(new GenericParameter("T" + dictGit.ElementType.GenericParameters.Count, dictGit.ElementType));
        var dictTryGet = new MethodReference("TryGetValue", module.TypeSystem.Boolean, dictGit) { HasThis = true };
        dictTryGet.Parameters.Add(new ParameterDefinition(dictGit.ElementType.GenericParameters[0]));
        dictTryGet.Parameters.Add(new ParameterDefinition(new ByReferenceType(dictGit.ElementType.GenericParameters[1])));

        var fontCacheGit = new GenericInstanceType(dictGit.ElementType);
        fontCacheGit.GenericArguments.Add(module.TypeSystem.String);
        fontCacheGit.GenericArguments.Add(fontAssetTd);
        var fontCacheCtor = new MethodReference(".ctor", module.TypeSystem.Void, fontCacheGit) { HasThis = true };
        var fontCacheTryGet = new MethodReference("TryGetValue", module.TypeSystem.Boolean, fontCacheGit) { HasThis = true };
        fontCacheTryGet.Parameters.Add(new ParameterDefinition(dictGit.ElementType.GenericParameters[0]));
        fontCacheTryGet.Parameters.Add(new ParameterDefinition(new ByReferenceType(dictGit.ElementType.GenericParameters[1])));
        var fontCacheSetItem = new MethodReference("set_Item", module.TypeSystem.Void, fontCacheGit) { HasThis = true };
        fontCacheSetItem.Parameters.Add(new ParameterDefinition(dictGit.ElementType.GenericParameters[0]));
        fontCacheSetItem.Parameters.Add(new ParameterDefinition(dictGit.ElementType.GenericParameters[1]));

        var fbListGit = (GenericInstanceType)fFallbackFonts.FieldType;
        while (fbListGit.ElementType.GenericParameters.Count < 1)
            fbListGit.ElementType.GenericParameters.Add(new GenericParameter("T", fbListGit.ElementType));
        var fbListCtor = new MethodReference(".ctor", module.TypeSystem.Void, fbListGit) { HasThis = true };
        var fbListCount = new MethodReference("get_Count", module.TypeSystem.Int32, fbListGit) { HasThis = true };
        var fbListItem = new MethodReference("get_Item", fbListGit.ElementType.GenericParameters[0], fbListGit) { HasThis = true };
        fbListItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var fbListAdd = new MethodReference("Add", module.TypeSystem.Void, fbListGit) { HasThis = true };
        fbListAdd.Parameters.Add(new ParameterDefinition(fbListGit.ElementType.GenericParameters[0]));

        // UGUI stencil masking hooks (real Assembly-CSharp-firstpass has TMP_MaterialManager + MaskableGraphic.m_MaskMaterial).
        TypeDefinition tmpMatMgr = module.GetType("TMPro.TMP_MaterialManager");
        MethodDefinition mmGetMatForRen = tmpMatMgr != null
            ? tmpMatMgr.Methods.FirstOrDefault(m => m.Name == "GetMaterialForRendering" && m.Parameters.Count == 2)
            : null;
        MethodDefinition mmReleaseStencil = tmpMatMgr != null
            ? tmpMatMgr.Methods.FirstOrDefault(m => m.Name == "ReleaseStencilMaterial" && m.Parameters.Count == 1)
            : null;
        MethodDefinition getModMat = tmpUgui.Methods.FirstOrDefault(m => m.Name == "GetModifiedMaterial" && m.Parameters.Count == 1);
        FieldReference fMaskMat = tmpUgui.Fields.FirstOrDefault(f => f.Name == "m_MaskMaterial")
            ?? tmpText.Fields.FirstOrDefault(f => f.Name == "m_MaskMaterial");
        if (fMaskMat == null && getModMat != null && getModMat.HasBody)
        {
            foreach (Instruction ins in getModMat.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                if (fr != null && fr.Name == "m_MaskMaterial")
                {
                    fMaskMat = fr;
                    break;
                }
            }
        }
        bool hasStencilOwnership = fMaskMat != null && mmReleaseStencil != null;

        var strGetLen = new MethodReference("get_Length", module.TypeSystem.Int32, module.TypeSystem.String) { HasThis = true };
        var strGetChars = new MethodReference("get_Chars", module.TypeSystem.Char, module.TypeSystem.String) { HasThis = true };
        strGetChars.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var strIsNullOrEmpty = new MethodReference("IsNullOrEmpty", module.TypeSystem.Boolean, module.TypeSystem.String) { HasThis = false };
        strIsNullOrEmpty.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var strToLowerInv = new MethodReference("ToLowerInvariant", module.TypeSystem.String, module.TypeSystem.String) { HasThis = true };
        var strConcat2 = new MethodReference("Concat", module.TypeSystem.String, module.TypeSystem.String) { HasThis = false };
        strConcat2.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        strConcat2.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        // FaceInfo and TMP_TextElement fields
        FieldDefinition fiPointSize = faceInfoTd.Fields.First(f => f.Name == "PointSize");
        FieldDefinition fiLineH = faceInfoTd.Fields.First(f => f.Name == "LineHeight");
        FieldDefinition fiAsc = faceInfoTd.Fields.First(f => f.Name == "Ascender");
        FieldDefinition fiDesc = faceInfoTd.Fields.First(f => f.Name == "Descender");
        FieldDefinition fiPad = faceInfoTd.Fields.First(f => f.Name == "Padding");
        FieldDefinition fiAtlasW = faceInfoTd.Fields.First(f => f.Name == "AtlasWidth");
        FieldDefinition fiAtlasH = faceInfoTd.Fields.First(f => f.Name == "AtlasHeight");

        FieldDefinition gX = textElemTd.Fields.First(f => f.Name == "x");
        FieldDefinition gY = textElemTd.Fields.First(f => f.Name == "y");
        FieldDefinition gW = textElemTd.Fields.First(f => f.Name == "width");
        FieldDefinition gH = textElemTd.Fields.First(f => f.Name == "height");
        FieldDefinition gXOff = textElemTd.Fields.First(f => f.Name == "xOffset");
        FieldDefinition gYOff = textElemTd.Fields.First(f => f.Name == "yOffset");
        FieldDefinition gXAdv = textElemTd.Fields.First(f => f.Name == "xAdvance");

        var tiCharCount = textInfoTd.Fields.Single(f => f.Name == "characterCount");
        var tiLineCount = textInfoTd.Fields.Single(f => f.Name == "lineCount");
        var tiPageCount = textInfoTd.Fields.Single(f => f.Name == "pageCount");
        var overflow = tmpText.Fields.Single(f => f.Name == "m_overflowMode");
        var pageToDisplay = tmpText.Fields.Single(f => f.Name == "m_pageToDisplay");
        int pageMode = (int)module.GetType("TMPro.TextOverflowModes").Fields.Single(f => f.Name == "Page").Constant;

        var sheet = module.GetType("TMPro.TMP_StyleSheet");
        var getSheet = sheet.Methods.Single(m => m.Name == "get_instance");
        var getStyle = sheet.Methods.Single(m => m.Name == "GetStyle" && m.Parameters.Count == 1 &&
                                                m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32);
        var style = module.GetType("TMPro.TMP_Style");
        var getDefinition = style.Methods.Single(m => m.Name == "get_styleOpeningDefinition");
        var markup = VitaOpt.MakeCompatTypeRef(module, "TmpMarkup");
        var pageBreaks = new MethodReference("PageBreaks", module.TypeSystem.String, markup);
        pageBreaks.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var selectPage = new MethodReference("SelectPage", module.TypeSystem.Int32, markup);
        var ints = new ArrayType(module.TypeSystem.Int32);
        var flags = new ArrayType(module.TypeSystem.Boolean);
        var byRefInt = new ByReferenceType(module.TypeSystem.Int32);
        foreach (var t in new TypeReference[] { ints, ints, ints, new ArrayType(module.TypeSystem.Single), flags,
            module.TypeSystem.Int32, module.TypeSystem.Single, module.TypeSystem.Single,
            module.TypeSystem.Int32, module.TypeSystem.Int32, byRefInt, byRefInt, byRefInt })
            selectPage.Parameters.Add(new ParameterDefinition(t));
        var alignmentAt = new MethodReference("AlignmentAt", module.TypeSystem.Int32, markup) { HasThis = true };
        alignmentAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        alignmentAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var isTagStart = new MethodReference("IsTagStart", module.TypeSystem.Boolean, markup);
        isTagStart.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        isTagStart.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var markupCtor = new MethodReference(".ctor", module.TypeSystem.Void, markup) { HasThis = true };
        markupCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        markupCtor.Parameters.Add(new ParameterDefinition(col32Type));
        markupCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        markupCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var cellAt = new MethodReference("CellAt", module.TypeSystem.Single, markup) { HasThis = true };
        cellAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var readTag = new MethodReference("Tag", module.TypeSystem.Int32, markup) { HasThis = true };
        readTag.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        for (int j = 0; j < 3; ++j) readTag.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var applyStyle = new MethodReference("Style", module.TypeSystem.Void, markup) { HasThis = true };
        applyStyle.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var colorAt = new MethodReference("ColorAt", col32Type, markup) { HasThis = true };
        colorAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var tryPosition = new MethodReference("TryPosition", module.TypeSystem.Boolean, markup) { HasThis = true };
        tryPosition.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        tryPosition.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        tryPosition.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Single)));
        var nextTab = new MethodReference("NextTab", module.TypeSystem.Single, markup);
        nextTab.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        nextTab.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        var fontAt = new MethodReference("FontAt", module.TypeSystem.String, markup) { HasThis = true };
        fontAt.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var isInvisible = new MethodReference("IsInvisibleGlyph", module.TypeSystem.Boolean, markup);
        isInvisible.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var isCjkBreak = new MethodReference("IsCjkBreak", module.TypeSystem.Boolean, markup);
        isCjkBreak.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var objArray = new ArrayType(module.TypeSystem.Object);
        var intJagged = new ArrayType(ints);
        var buildSubmeshes = new MethodReference("BuildSubmeshTriangles", module.TypeSystem.Int32, markup);
        buildSubmeshes.Parameters.Add(new ParameterDefinition(objArray));
        buildSubmeshes.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        buildSubmeshes.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
        buildSubmeshes.Parameters.Add(new ParameterDefinition(new ByReferenceType(objArray)));
        buildSubmeshes.Parameters.Add(new ParameterDefinition(new ByReferenceType(intJagged)));

        // Private state on TMP_Text for cached <font=...> loads and multi-submesh materials.
        var fFontCache = new FieldDefinition("__radicalFontCache",
            FieldAttributes.Private | FieldAttributes.Static, fontCacheGit);
        var fSubMats = new FieldDefinition("__radicalSubMaterials",
            FieldAttributes.Private, matArrayType);
        var fMaskMats = new FieldDefinition("__radicalMaskMaterials",
            FieldAttributes.Private, matArrayType);
        var fCustomMats = new FieldDefinition("__radicalCustomMats",
            FieldAttributes.Assembly, module.TypeSystem.Boolean);
        tmpText.Fields.Add(fFontCache);
        tmpText.Fields.Add(fSubMats);
        tmpText.Fields.Add(fMaskMats);
        tmpText.Fields.Add(fCustomMats);

        // Helper 1: TMP_Text::__RadicalFontScale(TMP_FontAsset font, float fontSize, bool isUGUI)
        var mFontScale = new MethodDefinition("__RadicalFontScale",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Single);
        mFontScale.Parameters.Add(new ParameterDefinition("font", ParameterAttributes.None, fontAssetTd));
        mFontScale.Parameters.Add(new ParameterDefinition("fontSize", ParameterAttributes.None, module.TypeSystem.Single));
        mFontScale.Parameters.Add(new ParameterDefinition("isUGUI", ParameterAttributes.None, module.TypeSystem.Boolean));
        tmpText.Methods.Add(mFontScale);
        mFontScale.Body = new MethodBody(mFontScale) { InitLocals = true };
        {
            var vSFi = new VariableDefinition(faceInfoTd);
            var vSVal = new VariableDefinition(module.TypeSystem.Single);
            mFontScale.Body.Variables.Add(vSFi);
            mFontScale.Body.Variables.Add(vSVal);
            var sil = mFontScale.Body.GetILProcessor();
            var sUseDefault = sil.Create(OpCodes.Ldc_R4, 1f);
            var sCheckUgui = sil.Create(OpCodes.Ldarg_2);
            var sRet = sil.Create(OpCodes.Ldloc, vSVal);
            sil.Emit(OpCodes.Ldarg_0);
            sil.Emit(OpCodes.Callvirt, getFaceInfo);
            sil.Emit(OpCodes.Stloc, vSFi);
            sil.Emit(OpCodes.Ldloc, vSFi);
            sil.Emit(OpCodes.Brfalse, sUseDefault);
            sil.Emit(OpCodes.Ldloc, vSFi);
            sil.Emit(OpCodes.Ldfld, fiPointSize);
            sil.Emit(OpCodes.Ldc_R4, 0.1f);
            sil.Emit(OpCodes.Ble_Un, sUseDefault);
            sil.Emit(OpCodes.Ldarg_1);
            sil.Emit(OpCodes.Ldloc, vSFi);
            sil.Emit(OpCodes.Ldfld, fiPointSize);
            sil.Emit(OpCodes.Div);
            sil.Emit(OpCodes.Stloc, vSVal);
            sil.Emit(OpCodes.Br, sCheckUgui);
            sil.Append(sUseDefault);
            sil.Emit(OpCodes.Stloc, vSVal);
            sil.Append(sCheckUgui);
            sil.Emit(OpCodes.Brtrue, sRet);
            sil.Emit(OpCodes.Ldloc, vSVal);
            sil.Emit(OpCodes.Ldc_R4, 0.1f);
            sil.Emit(OpCodes.Mul);
            sil.Emit(OpCodes.Stloc, vSVal);
            sil.Append(sRet);
            sil.Emit(OpCodes.Ret);
        }
        changed.Add(mFontScale);

        // Helper 2: TMP_Text::__RadicalTryFontGlyph(TMP_FontAsset font, int ch)
        var mTryFontGlyph = new MethodDefinition("__RadicalTryFontGlyph",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            glyphTd);
        mTryFontGlyph.Parameters.Add(new ParameterDefinition("font", ParameterAttributes.None, fontAssetTd));
        mTryFontGlyph.Parameters.Add(new ParameterDefinition("ch", ParameterAttributes.None, module.TypeSystem.Int32));
        tmpText.Methods.Add(mTryFontGlyph);
        mTryFontGlyph.Body = new MethodBody(mTryFontGlyph) { InitLocals = true };
        {
            var vTDict = new VariableDefinition(dictGit);
            var vTGlyph = new VariableDefinition(glyphTd);
            mTryFontGlyph.Body.Variables.Add(vTDict);
            mTryFontGlyph.Body.Variables.Add(vTGlyph);
            var til = mTryFontGlyph.Body.GetILProcessor();
            var tNull = til.Create(OpCodes.Ldnull);
            til.Emit(OpCodes.Ldarg_0);
            til.Emit(OpCodes.Ldnull);
            til.Emit(OpCodes.Call, uObjEq);
            til.Emit(OpCodes.Brtrue, tNull);
            til.Emit(OpCodes.Ldarg_0);
            til.Emit(OpCodes.Callvirt, getCharDict);
            til.Emit(OpCodes.Stloc, vTDict);
            til.Emit(OpCodes.Ldloc, vTDict);
            til.Emit(OpCodes.Brfalse, tNull);
            til.Emit(OpCodes.Ldloc, vTDict);
            til.Emit(OpCodes.Ldarg_1);
            til.Emit(OpCodes.Ldloca, vTGlyph);
            til.Emit(OpCodes.Callvirt, dictTryGet);
            til.Emit(OpCodes.Brfalse, tNull);
            til.Emit(OpCodes.Ldloc, vTGlyph);
            til.Emit(OpCodes.Ret);
            til.Append(tNull);
            til.Emit(OpCodes.Ret);
        }
        changed.Add(mTryFontGlyph);

        // Helper 3: TMP_Text::__RadicalLoadFont(string name)
        var mLoadFont = new MethodDefinition("__RadicalLoadFont",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            fontAssetTd);
        mLoadFont.Parameters.Add(new ParameterDefinition("name", ParameterAttributes.None, module.TypeSystem.String));
        tmpText.Methods.Add(mLoadFont);
        mLoadFont.Body = new MethodBody(mLoadFont) { InitLocals = true };
        {
            var vKey = new VariableDefinition(module.TypeSystem.String);
            var vCached = new VariableDefinition(fontAssetTd);
            var vPrefix = new VariableDefinition(module.TypeSystem.String);
            var vLoaded = new VariableDefinition(fontAssetTd);
            var vType = new VariableDefinition(sysTypeRef);
            mLoadFont.Body.Variables.Add(vKey);
            mLoadFont.Body.Variables.Add(vCached);
            mLoadFont.Body.Variables.Add(vPrefix);
            mLoadFont.Body.Variables.Add(vLoaded);
            mLoadFont.Body.Variables.Add(vType);
            var lil = mLoadFont.Body.GetILProcessor();
            var lNull = lil.Create(OpCodes.Ldnull);
            var lHaveCache = lil.Create(OpCodes.Ldsfld, fFontCache);
            var lLoad = lil.Create(OpCodes.Ldtoken, fontAssetTd);
            var lTryDirect = lil.Create(OpCodes.Ldloc, vLoaded);
            var lStore = lil.Create(OpCodes.Ldsfld, fFontCache);

            lil.Emit(OpCodes.Ldarg_0);
            lil.Emit(OpCodes.Call, strIsNullOrEmpty);
            lil.Emit(OpCodes.Brtrue, lNull);
            lil.Emit(OpCodes.Ldarg_0);
            lil.Emit(OpCodes.Callvirt, strToLowerInv);
            lil.Emit(OpCodes.Stloc, vKey);

            lil.Emit(OpCodes.Ldsfld, fFontCache);
            lil.Emit(OpCodes.Brtrue, lHaveCache);
            lil.Emit(OpCodes.Newobj, fontCacheCtor);
            lil.Emit(OpCodes.Stsfld, fFontCache);

            lil.Append(lHaveCache);
            lil.Emit(OpCodes.Ldloc, vKey);
            lil.Emit(OpCodes.Ldloca, vCached);
            lil.Emit(OpCodes.Callvirt, fontCacheTryGet);
            lil.Emit(OpCodes.Brfalse, lLoad);
            // Live Unity object hit
            var lCheckMiss = lil.Create(OpCodes.Ldloc, vCached);
            lil.Emit(OpCodes.Ldloc, vCached);
            lil.Emit(OpCodes.Ldnull);
            lil.Emit(OpCodes.Call, uObjNeq);
            lil.Emit(OpCodes.Brfalse, lCheckMiss);
            lil.Emit(OpCodes.Ldloc, vCached);
            lil.Emit(OpCodes.Ret);
            // Cached null miss vs unloaded native asset (non-null CLR ref with dead Unity ptr reloads)
            lil.Append(lCheckMiss);
            lil.Emit(OpCodes.Brtrue, lLoad);
            lil.Emit(OpCodes.Ldnull);
            lil.Emit(OpCodes.Ret);

            lil.Append(lLoad);
            lil.Emit(OpCodes.Call, getTypeFromHandle);
            lil.Emit(OpCodes.Stloc, vType);
            lil.Emit(OpCodes.Call, settingsGetInst);
            lil.Emit(OpCodes.Ldnull);
            lil.Emit(OpCodes.Call, uObjEq);
            lil.Emit(OpCodes.Brtrue, lTryDirect);
            lil.Emit(OpCodes.Call, settingsGetPath);
            lil.Emit(OpCodes.Stloc, vPrefix);
            lil.Emit(OpCodes.Ldloc, vPrefix);
            lil.Emit(OpCodes.Call, strIsNullOrEmpty);
            lil.Emit(OpCodes.Brtrue, lTryDirect);
            lil.Emit(OpCodes.Ldloc, vPrefix);
            lil.Emit(OpCodes.Ldarg_0);
            lil.Emit(OpCodes.Call, strConcat2);
            lil.Emit(OpCodes.Ldloc, vType);
            lil.Emit(OpCodes.Call, resourcesLoad);
            lil.Emit(OpCodes.Isinst, fontAssetTd);
            lil.Emit(OpCodes.Stloc, vLoaded);

            lil.Append(lTryDirect);
            lil.Emit(OpCodes.Ldnull);
            lil.Emit(OpCodes.Call, uObjNeq);
            lil.Emit(OpCodes.Brtrue, lStore);
            lil.Emit(OpCodes.Ldarg_0);
            lil.Emit(OpCodes.Ldloc, vType);
            lil.Emit(OpCodes.Call, resourcesLoad);
            lil.Emit(OpCodes.Isinst, fontAssetTd);
            lil.Emit(OpCodes.Stloc, vLoaded);

            lil.Append(lStore);
            lil.Emit(OpCodes.Ldloc, vKey);
            lil.Emit(OpCodes.Ldloc, vLoaded);
            lil.Emit(OpCodes.Callvirt, fontCacheSetItem);
            lil.Emit(OpCodes.Ldloc, vLoaded);
            lil.Emit(OpCodes.Ret);

            lil.Append(lNull);
            lil.Emit(OpCodes.Ret);
        }
        changed.Add(mLoadFont);

        // Helper 4: TMP_Text::__RadicalSearchFallbacks(List<TMP_FontAsset> list, int ch, out TMP_FontAsset resolved)
        // Strict FIFO breadth-first search with visited tracking and no arbitrary depth cutoff.
        var mSearchFallbacks = new MethodDefinition("__RadicalSearchFallbacks",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            glyphTd);
        mSearchFallbacks.Parameters.Add(new ParameterDefinition("list", ParameterAttributes.None, fbListGit));
        mSearchFallbacks.Parameters.Add(new ParameterDefinition("ch", ParameterAttributes.None, module.TypeSystem.Int32));
        mSearchFallbacks.Parameters.Add(new ParameterDefinition("resolved", ParameterAttributes.Out, new ByReferenceType(fontAssetTd)));
        tmpText.Methods.Add(mSearchFallbacks);
        mSearchFallbacks.Body = new MethodBody(mSearchFallbacks) { InitLocals = true };
        {
            var vCnt = new VariableDefinition(module.TypeSystem.Int32);
            var vIdx = new VariableDefinition(module.TypeSystem.Int32);
            var vFb = new VariableDefinition(fontAssetTd);
            var vG = new VariableDefinition(glyphTd);
            var vQueue = new VariableDefinition(fbListGit);
            var vHead = new VariableDefinition(module.TypeSystem.Int32);
            var vCur = new VariableDefinition(fontAssetTd);
            var vChildren = new VariableDefinition(fbListGit);
            var vChildCnt = new VariableDefinition(module.TypeSystem.Int32);
            var vQCnt = new VariableDefinition(module.TypeSystem.Int32);
            var vK = new VariableDefinition(module.TypeSystem.Int32);
            foreach (var v in new VariableDefinition[] { vCnt, vIdx, vFb, vG, vQueue, vHead, vCur, vChildren, vChildCnt, vQCnt, vK })
                mSearchFallbacks.Body.Variables.Add(v);
            var fil = mSearchFallbacks.Body.GetILProcessor();
            var fNull = fil.Create(OpCodes.Ldnull);

            // resolved = null;
            fil.Emit(OpCodes.Ldarg_2);
            fil.Emit(OpCodes.Ldnull);
            fil.Emit(OpCodes.Stind_Ref);
            fil.Emit(OpCodes.Ldarg_0);
            fil.Emit(OpCodes.Brfalse, fNull);
            fil.Emit(OpCodes.Ldarg_0);
            fil.Emit(OpCodes.Callvirt, fbListCount);
            fil.Emit(OpCodes.Stloc, vCnt);
            fil.Emit(OpCodes.Ldloc, vCnt);
            fil.Emit(OpCodes.Ldc_I4_0);
            fil.Emit(OpCodes.Ble, fNull);

            // Pass A: direct entries (level 1) in priority order without allocating a queue.
            fil.Emit(OpCodes.Ldc_I4_0);
            fil.Emit(OpCodes.Stloc, vIdx);
            var aCond = fil.Create(OpCodes.Ldloc, vIdx);
            var aBody = fil.Create(OpCodes.Ldarg_0);
            var aNext = fil.Create(OpCodes.Ldloc, vIdx);
            fil.Emit(OpCodes.Br, aCond);
            fil.Append(aBody);
            fil.Emit(OpCodes.Ldloc, vIdx);
            fil.Emit(OpCodes.Callvirt, fbListItem);
            fil.Emit(OpCodes.Stloc, vFb);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Ldarg_1);
            fil.Emit(OpCodes.Call, mTryFontGlyph);
            fil.Emit(OpCodes.Stloc, vG);
            fil.Emit(OpCodes.Ldloc, vG);
            fil.Emit(OpCodes.Brfalse, aNext);
            fil.Emit(OpCodes.Ldarg_2);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Stind_Ref);
            fil.Emit(OpCodes.Ldloc, vG);
            fil.Emit(OpCodes.Ret);
            fil.Append(aNext);
            fil.Emit(OpCodes.Ldc_I4_1);
            fil.Emit(OpCodes.Add);
            fil.Emit(OpCodes.Stloc, vIdx);
            fil.Append(aCond);
            fil.Emit(OpCodes.Ldloc, vCnt);
            fil.Emit(OpCodes.Blt, aBody);

            // Pass B: true FIFO queue (append-only List<TMP_FontAsset> also acts as visited set).
            fil.Emit(OpCodes.Newobj, fbListCtor);
            fil.Emit(OpCodes.Stloc, vQueue);

            // Seed queue with unique live root entries so their children expand in strict FIFO order.
            fil.Emit(OpCodes.Ldc_I4_0);
            fil.Emit(OpCodes.Stloc, vIdx);
            var sCond = fil.Create(OpCodes.Ldloc, vIdx);
            var sBody = fil.Create(OpCodes.Ldarg_0);
            var sNext = fil.Create(OpCodes.Ldloc, vIdx);
            fil.Emit(OpCodes.Br, sCond);
            fil.Append(sBody);
            fil.Emit(OpCodes.Ldloc, vIdx);
            fil.Emit(OpCodes.Callvirt, fbListItem);
            fil.Emit(OpCodes.Stloc, vFb);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Ldnull);
            fil.Emit(OpCodes.Call, uObjEq);
            fil.Emit(OpCodes.Brtrue, sNext);
            fil.Emit(OpCodes.Ldloc, vQueue);
            fil.Emit(OpCodes.Callvirt, fbListCount);
            fil.Emit(OpCodes.Stloc, vQCnt);
            fil.Emit(OpCodes.Ldc_I4_0);
            fil.Emit(OpCodes.Stloc, vK);
            var sDupCond = fil.Create(OpCodes.Ldloc, vK);
            var sDupBody = fil.Create(OpCodes.Ldloc, vQueue);
            fil.Emit(OpCodes.Br, sDupCond);
            fil.Append(sDupBody);
            fil.Emit(OpCodes.Ldloc, vK);
            fil.Emit(OpCodes.Callvirt, fbListItem);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Call, uObjEq);
            fil.Emit(OpCodes.Brtrue, sNext);
            fil.Emit(OpCodes.Ldloc, vK);
            fil.Emit(OpCodes.Ldc_I4_1);
            fil.Emit(OpCodes.Add);
            fil.Emit(OpCodes.Stloc, vK);
            fil.Append(sDupCond);
            fil.Emit(OpCodes.Ldloc, vQCnt);
            fil.Emit(OpCodes.Blt, sDupBody);
            fil.Emit(OpCodes.Ldloc, vQueue);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Callvirt, fbListAdd);
            fil.Append(sNext);
            fil.Emit(OpCodes.Ldc_I4_1);
            fil.Emit(OpCodes.Add);
            fil.Emit(OpCodes.Stloc, vIdx);
            fil.Append(sCond);
            fil.Emit(OpCodes.Ldloc, vCnt);
            fil.Emit(OpCodes.Blt, sBody);

            // Expand FIFO queue level-by-level until exhausted.
            fil.Emit(OpCodes.Ldc_I4_0);
            fil.Emit(OpCodes.Stloc, vHead);
            var qCond = fil.Create(OpCodes.Ldloc, vHead);
            var qBody = fil.Create(OpCodes.Ldloc, vQueue);
            var qNext = fil.Create(OpCodes.Ldloc, vHead);
            fil.Emit(OpCodes.Br, qCond);
            fil.Append(qBody);
            fil.Emit(OpCodes.Ldloc, vHead);
            fil.Emit(OpCodes.Callvirt, fbListItem);
            fil.Emit(OpCodes.Stloc, vCur);
            fil.Emit(OpCodes.Ldloc, vCur);
            fil.Emit(OpCodes.Ldfld, fFallbackFonts);
            fil.Emit(OpCodes.Stloc, vChildren);
            fil.Emit(OpCodes.Ldloc, vChildren);
            fil.Emit(OpCodes.Brfalse, qNext);
            fil.Emit(OpCodes.Ldloc, vChildren);
            fil.Emit(OpCodes.Callvirt, fbListCount);
            fil.Emit(OpCodes.Stloc, vChildCnt);
            fil.Emit(OpCodes.Ldc_I4_0);
            fil.Emit(OpCodes.Stloc, vIdx);
            var cCond = fil.Create(OpCodes.Ldloc, vIdx);
            var cBody = fil.Create(OpCodes.Ldloc, vChildren);
            var cNext = fil.Create(OpCodes.Ldloc, vIdx);
            fil.Emit(OpCodes.Br, cCond);
            fil.Append(cBody);
            fil.Emit(OpCodes.Ldloc, vIdx);
            fil.Emit(OpCodes.Callvirt, fbListItem);
            fil.Emit(OpCodes.Stloc, vFb);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Ldnull);
            fil.Emit(OpCodes.Call, uObjEq);
            fil.Emit(OpCodes.Brtrue, cNext);
            fil.Emit(OpCodes.Ldloc, vQueue);
            fil.Emit(OpCodes.Callvirt, fbListCount);
            fil.Emit(OpCodes.Stloc, vQCnt);
            fil.Emit(OpCodes.Ldc_I4_0);
            fil.Emit(OpCodes.Stloc, vK);
            var cDupCond = fil.Create(OpCodes.Ldloc, vK);
            var cDupBody = fil.Create(OpCodes.Ldloc, vQueue);
            fil.Emit(OpCodes.Br, cDupCond);
            fil.Append(cDupBody);
            fil.Emit(OpCodes.Ldloc, vK);
            fil.Emit(OpCodes.Callvirt, fbListItem);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Call, uObjEq);
            fil.Emit(OpCodes.Brtrue, cNext);
            fil.Emit(OpCodes.Ldloc, vK);
            fil.Emit(OpCodes.Ldc_I4_1);
            fil.Emit(OpCodes.Add);
            fil.Emit(OpCodes.Stloc, vK);
            fil.Append(cDupCond);
            fil.Emit(OpCodes.Ldloc, vQCnt);
            fil.Emit(OpCodes.Blt, cDupBody);
            fil.Emit(OpCodes.Ldloc, vQueue);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Callvirt, fbListAdd);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Ldarg_1);
            fil.Emit(OpCodes.Call, mTryFontGlyph);
            fil.Emit(OpCodes.Stloc, vG);
            fil.Emit(OpCodes.Ldloc, vG);
            fil.Emit(OpCodes.Brfalse, cNext);
            fil.Emit(OpCodes.Ldarg_2);
            fil.Emit(OpCodes.Ldloc, vFb);
            fil.Emit(OpCodes.Stind_Ref);
            fil.Emit(OpCodes.Ldloc, vG);
            fil.Emit(OpCodes.Ret);
            fil.Append(cNext);
            fil.Emit(OpCodes.Ldc_I4_1);
            fil.Emit(OpCodes.Add);
            fil.Emit(OpCodes.Stloc, vIdx);
            fil.Append(cCond);
            fil.Emit(OpCodes.Ldloc, vChildCnt);
            fil.Emit(OpCodes.Blt, cBody);
            fil.Append(qNext);
            fil.Emit(OpCodes.Ldc_I4_1);
            fil.Emit(OpCodes.Add);
            fil.Emit(OpCodes.Stloc, vHead);
            fil.Append(qCond);
            fil.Emit(OpCodes.Ldloc, vQueue);
            fil.Emit(OpCodes.Callvirt, fbListCount);
            fil.Emit(OpCodes.Blt, qBody);

            fil.Append(fNull);
            fil.Emit(OpCodes.Ret);
        }
        changed.Add(mSearchFallbacks);

        // Helper 5: TMP_Text::__RadicalResolveGlyph(TMP_FontAsset primary, string fontName, int ch, out TMP_FontAsset resolved)
        var mResolveGlyph = new MethodDefinition("__RadicalResolveGlyph",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            glyphTd);
        mResolveGlyph.Parameters.Add(new ParameterDefinition("primary", ParameterAttributes.None, fontAssetTd));
        mResolveGlyph.Parameters.Add(new ParameterDefinition("fontName", ParameterAttributes.None, module.TypeSystem.String));
        mResolveGlyph.Parameters.Add(new ParameterDefinition("ch", ParameterAttributes.None, module.TypeSystem.Int32));
        mResolveGlyph.Parameters.Add(new ParameterDefinition("resolved", ParameterAttributes.Out, new ByReferenceType(fontAssetTd)));
        tmpText.Methods.Add(mResolveGlyph);
        mResolveGlyph.Body = new MethodBody(mResolveGlyph) { InitLocals = true };
        {
            var vOv = new VariableDefinition(fontAssetTd);
            var vRg = new VariableDefinition(glyphTd);
            mResolveGlyph.Body.Variables.Add(vOv);
            mResolveGlyph.Body.Variables.Add(vRg);
            var ril = mResolveGlyph.Body.GetILProcessor();
            var rPrimary = ril.Create(OpCodes.Ldarg_0);
            var rPrimFb = ril.Create(OpCodes.Ldarg_0);
            var rGlobal = ril.Create(OpCodes.Call, settingsGetInst);
            var rNull = ril.Create(OpCodes.Ldnull);

            ril.Emit(OpCodes.Ldarg_3);
            ril.Emit(OpCodes.Ldnull);
            ril.Emit(OpCodes.Stind_Ref);

            // 1. Explicit <font=name> override font (e.g. <font=illegible>).
            ril.Emit(OpCodes.Ldarg_1);
            ril.Emit(OpCodes.Call, strIsNullOrEmpty);
            ril.Emit(OpCodes.Brtrue, rPrimary);
            ril.Emit(OpCodes.Ldarg_1);
            ril.Emit(OpCodes.Call, mLoadFont);
            ril.Emit(OpCodes.Stloc, vOv);
            ril.Emit(OpCodes.Ldloc, vOv);
            ril.Emit(OpCodes.Ldnull);
            ril.Emit(OpCodes.Call, uObjEq);
            ril.Emit(OpCodes.Brtrue, rPrimary);
            ril.Emit(OpCodes.Ldloc, vOv);
            ril.Emit(OpCodes.Ldarg_2);
            ril.Emit(OpCodes.Call, mTryFontGlyph);
            ril.Emit(OpCodes.Stloc, vRg);
            var rOvFb = ril.Create(OpCodes.Ldloc, vOv);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Brfalse, rOvFb);
            ril.Emit(OpCodes.Ldarg_3);
            ril.Emit(OpCodes.Ldloc, vOv);
            ril.Emit(OpCodes.Stind_Ref);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Ret);
            ril.Append(rOvFb);
            ril.Emit(OpCodes.Ldfld, fFallbackFonts);
            ril.Emit(OpCodes.Ldarg_2);
            ril.Emit(OpCodes.Ldarg_3);
            ril.Emit(OpCodes.Call, mSearchFallbacks);
            ril.Emit(OpCodes.Stloc, vRg);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Brfalse, rPrimary);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Ret);

            // 2. Component primary font.
            ril.Append(rPrimary);
            ril.Emit(OpCodes.Ldarg_2);
            ril.Emit(OpCodes.Call, mTryFontGlyph);
            ril.Emit(OpCodes.Stloc, vRg);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Brfalse, rPrimFb);
            ril.Emit(OpCodes.Ldarg_3);
            ril.Emit(OpCodes.Ldarg_0);
            ril.Emit(OpCodes.Stind_Ref);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Ret);

            // 3. Primary font fallback chain.
            ril.Append(rPrimFb);
            ril.Emit(OpCodes.Ldfld, fFallbackFonts);
            ril.Emit(OpCodes.Ldarg_2);
            ril.Emit(OpCodes.Ldarg_3);
            ril.Emit(OpCodes.Call, mSearchFallbacks);
            ril.Emit(OpCodes.Stloc, vRg);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Brfalse, rGlobal);
            ril.Emit(OpCodes.Ldloc, vRg);
            ril.Emit(OpCodes.Ret);

            // 4. Global TMP_Settings fallback chain.
            ril.Append(rGlobal);
            ril.Emit(OpCodes.Ldnull);
            ril.Emit(OpCodes.Call, uObjEq);
            ril.Emit(OpCodes.Brtrue, rNull);
            ril.Emit(OpCodes.Call, settingsGetFallbacks);
            ril.Emit(OpCodes.Ldarg_2);
            ril.Emit(OpCodes.Ldarg_3);
            ril.Emit(OpCodes.Call, mSearchFallbacks);
            ril.Emit(OpCodes.Ret);

            ril.Append(rNull);
            ril.Emit(OpCodes.Ret);
        }
        changed.Add(mResolveGlyph);

        // Helpers 5b/5c: release owned multi-submesh UGUI stencil materials without leaking.
        MethodDefinition mReleaseMaskArray = null;
        MethodDefinition mReleaseMaskMats = null;
        if (hasStencilOwnership)
        {
            mReleaseMaskArray = new MethodDefinition("__RadicalReleaseMaskArray",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            mReleaseMaskArray.Parameters.Add(new ParameterDefinition("mats", ParameterAttributes.None, matArrayType));
            tmpText.Methods.Add(mReleaseMaskArray);
            mReleaseMaskArray.Body = new MethodBody(mReleaseMaskArray) { InitLocals = true };
            {
                var vRi = new VariableDefinition(module.TypeSystem.Int32);
                var vRm = new VariableDefinition(matType);
                mReleaseMaskArray.Body.Variables.Add(vRi);
                mReleaseMaskArray.Body.Variables.Add(vRm);
                var ril = mReleaseMaskArray.Body.GetILProcessor();
                var rRet = ril.Create(OpCodes.Ret);
                ril.Emit(OpCodes.Ldarg_0);
                ril.Emit(OpCodes.Brfalse, rRet);
                ril.Emit(OpCodes.Ldc_I4_0);
                ril.Emit(OpCodes.Stloc, vRi);
                var rCond = ril.Create(OpCodes.Ldloc, vRi);
                var rBody = ril.Create(OpCodes.Ldarg_0);
                var rNext = ril.Create(OpCodes.Ldloc, vRi);
                ril.Emit(OpCodes.Br, rCond);
                ril.Append(rBody);
                ril.Emit(OpCodes.Ldloc, vRi);
                ril.Emit(OpCodes.Ldelem_Ref);
                ril.Emit(OpCodes.Stloc, vRm);
                ril.Emit(OpCodes.Ldloc, vRm);
                ril.Emit(OpCodes.Ldnull);
                ril.Emit(OpCodes.Call, uObjEq);
                ril.Emit(OpCodes.Brtrue, rNext);
                ril.Emit(OpCodes.Ldloc, vRm);
                ril.Emit(OpCodes.Call, mmReleaseStencil);
                ril.Append(rNext);
                ril.Emit(OpCodes.Ldc_I4_1);
                ril.Emit(OpCodes.Add);
                ril.Emit(OpCodes.Stloc, vRi);
                ril.Append(rCond);
                ril.Emit(OpCodes.Ldarg_0);
                ril.Emit(OpCodes.Ldlen);
                ril.Emit(OpCodes.Conv_I4);
                ril.Emit(OpCodes.Blt, rBody);
                ril.Append(rRet);
            }
            changed.Add(mReleaseMaskArray);

            mReleaseMaskMats = new MethodDefinition("__RadicalReleaseMaskMaterials",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            mReleaseMaskMats.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, tmpText));
            tmpText.Methods.Add(mReleaseMaskMats);
            mReleaseMaskMats.Body = new MethodBody(mReleaseMaskMats) { InitLocals = true };
            {
                var vArr = new VariableDefinition(matArrayType);
                mReleaseMaskMats.Body.Variables.Add(vArr);
                var ril = mReleaseMaskMats.Body.GetILProcessor();
                var rRet = ril.Create(OpCodes.Ret);
                ril.Emit(OpCodes.Ldarg_0);
                ril.Emit(OpCodes.Ldfld, fMaskMats);
                ril.Emit(OpCodes.Stloc, vArr);
                ril.Emit(OpCodes.Ldloc, vArr);
                ril.Emit(OpCodes.Brfalse, rRet);
                ril.Emit(OpCodes.Ldarg_0);
                ril.Emit(OpCodes.Ldnull);
                ril.Emit(OpCodes.Stfld, fMaskMats);
                ril.Emit(OpCodes.Ldloc, vArr);
                ril.Emit(OpCodes.Call, mReleaseMaskArray);
                ril.Append(rRet);
            }
            changed.Add(mReleaseMaskMats);
        }

        // Helper 6: TMP_Text::__RadicalApplyMaterials(TMP_Text self, bool isUGUI)
        var mApplyMats = new MethodDefinition("__RadicalApplyMaterials",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        mApplyMats.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, tmpText));
        mApplyMats.Parameters.Add(new ParameterDefinition("isUGUI", ParameterAttributes.None, module.TypeSystem.Boolean));
        tmpText.Methods.Add(mApplyMats);
        mApplyMats.Body = new MethodBody(mApplyMats) { InitLocals = true };
        {
            var vMats = new VariableDefinition(matArrayType);
            var vUgui = new VariableDefinition(tmpUgui);
            var vACr = new VariableDefinition(getCanvasRen.ReturnType);
            var vSm = new VariableDefinition(matType);
            var vPrimRen = new VariableDefinition(matType);
            var vMi = new VariableDefinition(module.TypeSystem.Int32);
            var vCurM = new VariableDefinition(matType);
            var vModM = new VariableDefinition(matType);
            var vOldOwned = new VariableDefinition(matArrayType);
            var vNewOwned = new VariableDefinition(matArrayType);
            var vSavedMask = new VariableDefinition(matType);
            var vAcqMask = new VariableDefinition(matType);
            var vHasOwned = new VariableDefinition(module.TypeSystem.Boolean);
            var vT3d = new VariableDefinition(tmp3d);
            var vRen = new VariableDefinition(getRenderer.ReturnType);
            var vSingle = new VariableDefinition(matArrayType);
            foreach (var v in new VariableDefinition[] { vMats, vUgui, vACr, vSm, vPrimRen, vMi, vCurM, vModM, vOldOwned, vNewOwned, vSavedMask, vAcqMask, vHasOwned, vT3d, vRen, vSingle })
                mApplyMats.Body.Variables.Add(v);
            var ail = mApplyMats.Body.GetILProcessor();
            var aRet = ail.Create(OpCodes.Ret);
            var a3d = ail.Create(OpCodes.Ldarg_0);

            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldfld, fSubMats);
            ail.Emit(OpCodes.Stloc, vMats);
            ail.Emit(OpCodes.Ldarg_1);
            ail.Emit(OpCodes.Brfalse, a3d);

            // UGUI CanvasRenderer path
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Isinst, tmpUgui);
            ail.Emit(OpCodes.Stloc, vUgui);
            ail.Emit(OpCodes.Ldloc, vUgui);
            ail.Emit(OpCodes.Brfalse, aRet);
            ail.Emit(OpCodes.Ldloc, vUgui);
            ail.Emit(OpCodes.Callvirt, getCanvasRen);
            ail.Emit(OpCodes.Stloc, vACr);
            ail.Emit(OpCodes.Ldloc, vACr);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjEq);
            ail.Emit(OpCodes.Brtrue, aRet);

            var uRestore = ail.Create(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Brfalse, uRestore);
            ail.Emit(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Ldlen);
            ail.Emit(OpCodes.Conv_I4);
            ail.Emit(OpCodes.Ldc_I4_0);
            ail.Emit(OpCodes.Ble, uRestore);

            // Multi-material / non-primary UGUI binding: clear bound _MainTex override so each submesh reads its own material's atlas,
            // and apply UGUI masking (GetMaterialForRendering / GetModifiedMaterial) to EVERY submesh without leaking stencil materials.
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldc_I4_1);
            ail.Emit(OpCodes.Stfld, fCustomMats);
            if (hasStencilOwnership)
            {
                ail.Emit(OpCodes.Ldarg_0);
                ail.Emit(OpCodes.Ldfld, fMaskMats);
                ail.Emit(OpCodes.Stloc, vOldOwned);
                ail.Emit(OpCodes.Ldarg_0);
                ail.Emit(OpCodes.Ldnull);
                ail.Emit(OpCodes.Stfld, fMaskMats);
                ail.Emit(OpCodes.Ldloc, vMats);
                ail.Emit(OpCodes.Ldlen);
                ail.Emit(OpCodes.Conv_I4);
                ail.Emit(OpCodes.Newarr, matType);
                ail.Emit(OpCodes.Stloc, vNewOwned);
                ail.Emit(OpCodes.Ldloc, vUgui);
                ail.Emit(OpCodes.Ldfld, fMaskMat);
                ail.Emit(OpCodes.Stloc, vSavedMask);
                ail.Emit(OpCodes.Ldloc, vUgui);
                ail.Emit(OpCodes.Ldnull);
                ail.Emit(OpCodes.Stfld, fMaskMat);
                ail.Emit(OpCodes.Ldc_I4_0);
                ail.Emit(OpCodes.Stloc, vHasOwned);
            }
            else if (mmGetMatForRen == null && getModMat == null)
            {
                ail.Emit(OpCodes.Ldarg_0);
                ail.Emit(OpCodes.Ldfld, fSharedMat);
                ail.Emit(OpCodes.Stloc, vSm);
                var uAfterPrim = ail.Create(OpCodes.Nop);
                ail.Emit(OpCodes.Ldloc, vSm);
                ail.Emit(OpCodes.Ldnull);
                ail.Emit(OpCodes.Call, uObjEq);
                ail.Emit(OpCodes.Brtrue, uAfterPrim);
                ail.Emit(OpCodes.Ldloc, vUgui);
                ail.Emit(OpCodes.Callvirt, getMatForRen);
                ail.Emit(OpCodes.Stloc, vPrimRen);
                ail.Append(uAfterPrim);
            }
            ail.Emit(OpCodes.Ldloc, vACr);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Callvirt, crSetTex);
            ail.Emit(OpCodes.Ldloc, vACr);
            ail.Emit(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Ldlen);
            ail.Emit(OpCodes.Conv_I4);
            ail.Emit(OpCodes.Callvirt, crSetMatCount);
            ail.Emit(OpCodes.Ldc_I4_0);
            ail.Emit(OpCodes.Stloc, vMi);
            var uCond = ail.Create(OpCodes.Ldloc, vMi);
            var uBody = ail.Create(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Br, uCond);
            ail.Append(uBody);
            ail.Emit(OpCodes.Ldloc, vMi);
            ail.Emit(OpCodes.Ldelem_Ref);
            ail.Emit(OpCodes.Stloc, vCurM);
            var uSetM = ail.Create(OpCodes.Ldloc, vACr);
            ail.Emit(OpCodes.Ldloc, vCurM);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjEq);
            ail.Emit(OpCodes.Brtrue, uSetM);
            if (mmGetMatForRen != null || getModMat != null)
            {
                if (hasStencilOwnership)
                {
                    ail.Emit(OpCodes.Ldloc, vUgui);
                    ail.Emit(OpCodes.Ldnull);
                    ail.Emit(OpCodes.Stfld, fMaskMat);
                }
                ail.Emit(OpCodes.Ldloc, vUgui);
                ail.Emit(OpCodes.Ldloc, vCurM);
                if (mmGetMatForRen != null)
                    ail.Emit(OpCodes.Call, mmGetMatForRen);
                else
                    ail.Emit(OpCodes.Callvirt, getModMat);
                ail.Emit(OpCodes.Stloc, vModM);
                if (hasStencilOwnership)
                {
                    ail.Emit(OpCodes.Ldloc, vUgui);
                    ail.Emit(OpCodes.Ldfld, fMaskMat);
                    ail.Emit(OpCodes.Stloc, vAcqMask);
                    ail.Emit(OpCodes.Ldloc, vUgui);
                    ail.Emit(OpCodes.Ldnull);
                    ail.Emit(OpCodes.Stfld, fMaskMat);
                    ail.Emit(OpCodes.Ldloc, vNewOwned);
                    ail.Emit(OpCodes.Ldloc, vMi);
                    ail.Emit(OpCodes.Ldloc, vAcqMask);
                    ail.Emit(OpCodes.Stelem_Ref);
                    var uNoAcq = ail.Create(OpCodes.Nop);
                    ail.Emit(OpCodes.Ldloc, vAcqMask);
                    ail.Emit(OpCodes.Ldnull);
                    ail.Emit(OpCodes.Call, uObjEq);
                    ail.Emit(OpCodes.Brtrue, uNoAcq);
                    ail.Emit(OpCodes.Ldc_I4_1);
                    ail.Emit(OpCodes.Stloc, vHasOwned);
                    ail.Append(uNoAcq);
                }
                ail.Emit(OpCodes.Ldloc, vModM);
                ail.Emit(OpCodes.Ldnull);
                ail.Emit(OpCodes.Call, uObjEq);
                ail.Emit(OpCodes.Brtrue, uSetM);
                ail.Emit(OpCodes.Ldloc, vModM);
                ail.Emit(OpCodes.Stloc, vCurM);
            }
            else
            {
                ail.Emit(OpCodes.Ldloc, vPrimRen);
                ail.Emit(OpCodes.Ldnull);
                ail.Emit(OpCodes.Call, uObjEq);
                ail.Emit(OpCodes.Brtrue, uSetM);
                ail.Emit(OpCodes.Ldloc, vCurM);
                ail.Emit(OpCodes.Ldloc, vSm);
                ail.Emit(OpCodes.Call, uObjEq);
                ail.Emit(OpCodes.Brfalse, uSetM);
                ail.Emit(OpCodes.Ldloc, vPrimRen);
                ail.Emit(OpCodes.Stloc, vCurM);
            }
            ail.Append(uSetM);
            ail.Emit(OpCodes.Ldloc, vCurM);
            ail.Emit(OpCodes.Ldloc, vMi);
            ail.Emit(OpCodes.Callvirt, crSetMatIdx);
            ail.Emit(OpCodes.Ldloc, vMi);
            ail.Emit(OpCodes.Ldc_I4_1);
            ail.Emit(OpCodes.Add);
            ail.Emit(OpCodes.Stloc, vMi);
            ail.Append(uCond);
            ail.Emit(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Ldlen);
            ail.Emit(OpCodes.Conv_I4);
            ail.Emit(OpCodes.Blt, uBody);
            if (hasStencilOwnership)
            {
                var uAfterStoreOwned = ail.Create(OpCodes.Nop);
                ail.Emit(OpCodes.Ldloc, vHasOwned);
                ail.Emit(OpCodes.Brfalse, uAfterStoreOwned);
                ail.Emit(OpCodes.Ldarg_0);
                ail.Emit(OpCodes.Ldloc, vNewOwned);
                ail.Emit(OpCodes.Stfld, fMaskMats);
                ail.Append(uAfterStoreOwned);
                var uAfterRelSaved = ail.Create(OpCodes.Nop);
                ail.Emit(OpCodes.Ldloc, vSavedMask);
                ail.Emit(OpCodes.Ldnull);
                ail.Emit(OpCodes.Call, uObjEq);
                ail.Emit(OpCodes.Brtrue, uAfterRelSaved);
                ail.Emit(OpCodes.Ldloc, vSavedMask);
                ail.Emit(OpCodes.Call, mmReleaseStencil);
                ail.Append(uAfterRelSaved);
                ail.Emit(OpCodes.Ldloc, vOldOwned);
                ail.Emit(OpCodes.Call, mReleaseMaskArray);
            }
            ail.Emit(OpCodes.Ret);

            // Restore single primary material on UGUI when transitioning back from custom/multi-submesh.
            // Mirrors the 3D path's m_fontAsset.material fallback and clears __radicalCustomMats ONLY after restoration succeeds.
            ail.Append(uRestore);
            ail.Emit(OpCodes.Ldfld, fCustomMats);
            ail.Emit(OpCodes.Brfalse, aRet);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldfld, fSharedMat);
            ail.Emit(OpCodes.Stloc, vSm);
            var uHaveSm = ail.Create(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjNeq);
            ail.Emit(OpCodes.Brtrue, uHaveSm);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldfld, fFontAsset);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjEq);
            ail.Emit(OpCodes.Brtrue, aRet);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldfld, fFontAsset);
            ail.Emit(OpCodes.Ldfld, fAssetMat);
            ail.Emit(OpCodes.Stloc, vSm);
            ail.Append(uHaveSm);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjEq);
            ail.Emit(OpCodes.Brtrue, aRet);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Stloc, vPrimRen);
            if (mmGetMatForRen != null)
            {
                ail.Emit(OpCodes.Ldloc, vUgui);
                ail.Emit(OpCodes.Ldloc, vSm);
                ail.Emit(OpCodes.Call, mmGetMatForRen);
                ail.Emit(OpCodes.Stloc, vPrimRen);
            }
            else if (getModMat != null)
            {
                ail.Emit(OpCodes.Ldloc, vUgui);
                ail.Emit(OpCodes.Ldloc, vSm);
                ail.Emit(OpCodes.Callvirt, getModMat);
                ail.Emit(OpCodes.Stloc, vPrimRen);
            }
            else
            {
                var uSkipRenProp = ail.Create(OpCodes.Nop);
                ail.Emit(OpCodes.Ldarg_0);
                ail.Emit(OpCodes.Ldfld, fSharedMat);
                ail.Emit(OpCodes.Ldnull);
                ail.Emit(OpCodes.Call, uObjEq);
                ail.Emit(OpCodes.Brtrue, uSkipRenProp);
                ail.Emit(OpCodes.Ldloc, vUgui);
                ail.Emit(OpCodes.Callvirt, getMatForRen);
                ail.Emit(OpCodes.Stloc, vPrimRen);
                ail.Append(uSkipRenProp);
            }
            var uHavePrimRen = ail.Create(OpCodes.Nop);
            ail.Emit(OpCodes.Ldloc, vPrimRen);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjNeq);
            ail.Emit(OpCodes.Brtrue, uHavePrimRen);
            ail.Emit(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Stloc, vPrimRen);
            ail.Append(uHavePrimRen);
            if (hasStencilOwnership)
            {
                ail.Emit(OpCodes.Ldarg_0);
                ail.Emit(OpCodes.Call, mReleaseMaskMats);
            }
            ail.Emit(OpCodes.Ldloc, vACr);
            ail.Emit(OpCodes.Ldc_I4_1);
            ail.Emit(OpCodes.Callvirt, crSetMatCount);
            ail.Emit(OpCodes.Ldloc, vACr);
            ail.Emit(OpCodes.Ldloc, vPrimRen);
            ail.Emit(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Ldsfld, fIdMainTex);
            ail.Emit(OpCodes.Callvirt, matGetTex);
            ail.Emit(OpCodes.Callvirt, crSetMatTex);
            // Persist resolved fallback into m_sharedMaterial so subsequent OnDisable/OnEnable
            // UpdateMaterial() and RecalculateMasking() calls never bail out on a null/destroyed material.
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Stfld, fSharedMat);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldc_I4_0);
            ail.Emit(OpCodes.Stfld, fCustomMats);
            ail.Emit(OpCodes.Ret);

            // 3D MeshRenderer path
            ail.Append(a3d);
            ail.Emit(OpCodes.Isinst, tmp3d);
            ail.Emit(OpCodes.Stloc, vT3d);
            ail.Emit(OpCodes.Ldloc, vT3d);
            ail.Emit(OpCodes.Brfalse, aRet);
            ail.Emit(OpCodes.Ldloc, vT3d);
            ail.Emit(OpCodes.Callvirt, getRenderer);
            ail.Emit(OpCodes.Stloc, vRen);
            ail.Emit(OpCodes.Ldloc, vRen);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjEq);
            ail.Emit(OpCodes.Brtrue, aRet);

            var rRestore = ail.Create(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Brfalse, rRestore);
            ail.Emit(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Ldlen);
            ail.Emit(OpCodes.Conv_I4);
            ail.Emit(OpCodes.Ldc_I4_0);
            ail.Emit(OpCodes.Ble, rRestore);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldc_I4_1);
            ail.Emit(OpCodes.Stfld, fCustomMats);
            ail.Emit(OpCodes.Ldloc, vRen);
            ail.Emit(OpCodes.Ldloc, vMats);
            ail.Emit(OpCodes.Callvirt, renSetSharedMats);
            ail.Emit(OpCodes.Ret);

            ail.Append(rRestore);
            ail.Emit(OpCodes.Ldfld, fCustomMats);
            ail.Emit(OpCodes.Brfalse, aRet);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldfld, fSharedMat);
            ail.Emit(OpCodes.Stloc, vSm);
            var rHaveSm = ail.Create(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjNeq);
            ail.Emit(OpCodes.Brtrue, rHaveSm);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldfld, fFontAsset);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjEq);
            ail.Emit(OpCodes.Brtrue, aRet);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldfld, fFontAsset);
            ail.Emit(OpCodes.Ldfld, fAssetMat);
            ail.Emit(OpCodes.Stloc, vSm);
            ail.Append(rHaveSm);
            ail.Emit(OpCodes.Ldnull);
            ail.Emit(OpCodes.Call, uObjEq);
            ail.Emit(OpCodes.Brtrue, aRet);
            ail.Emit(OpCodes.Ldc_I4_1);
            ail.Emit(OpCodes.Newarr, matType);
            ail.Emit(OpCodes.Stloc, vSingle);
            ail.Emit(OpCodes.Ldloc, vSingle);
            ail.Emit(OpCodes.Ldc_I4_0);
            ail.Emit(OpCodes.Ldloc, vSm);
            ail.Emit(OpCodes.Stelem_Ref);
            ail.Emit(OpCodes.Ldloc, vRen);
            ail.Emit(OpCodes.Ldloc, vSingle);
            ail.Emit(OpCodes.Callvirt, renSetSharedMats);
            ail.Emit(OpCodes.Ldarg_0);
            ail.Emit(OpCodes.Ldc_I4_0);
            ail.Emit(OpCodes.Stfld, fCustomMats);
            ail.Append(aRet);
        }
        changed.Add(mApplyMats);

        // Create static helper TMP_Text::__RadicalGenerateMesh(TMP_Text self, bool isUGUI)
        var helper = new MethodDefinition("__RadicalGenerateMesh",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        helper.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, tmpText));
        helper.Parameters.Add(new ParameterDefinition("isUGUI", ParameterAttributes.None, module.TypeSystem.Boolean));
        tmpText.Methods.Add(helper);

        helper.Body = new MethodBody(helper) { InitLocals = true };
        var vText = new VariableDefinition(module.TypeSystem.String);
        var vLen = new VariableDefinition(module.TypeSystem.Int32);
        var vFont = new VariableDefinition(fontAssetTd);
        var vDict = new VariableDefinition(dictGit);
        var vFi = new VariableDefinition(faceInfoTd);
        var vMesh = new VariableDefinition(meshType);
        var vScale = new VariableDefinition(module.TypeSystem.Single);
        var vLineH = new VariableDefinition(module.TypeSystem.Single);
        var vAtlasW = new VariableDefinition(module.TypeSystem.Single);
        var vAtlasH = new VariableDefinition(module.TypeSystem.Single);
        var vPad = new VariableDefinition(module.TypeSystem.Single);
        var vRect = new VariableDefinition(rectType);
        var vXMin = new VariableDefinition(module.TypeSystem.Single);
        var vXMax = new VariableDefinition(module.TypeSystem.Single);
        var vYMin = new VariableDefinition(module.TypeSystem.Single);
        var vYMax = new VariableDefinition(module.TypeSystem.Single);
        var vCol32 = new VariableDefinition(col32Type);
        var vAlign = new VariableDefinition(module.TypeSystem.Int32);
        var vHAlign = new VariableDefinition(module.TypeSystem.Int32);
        var vVAlign = new VariableDefinition(module.TypeSystem.Int32);
        var vChars = new VariableDefinition(new ArrayType(module.TypeSystem.Int32)); // stripped visible/newline codes
        var vCharCnt = new VariableDefinition(module.TypeSystem.Int32);
        var vLineStart = new VariableDefinition(new ArrayType(module.TypeSystem.Int32));
        var vLineEnd = new VariableDefinition(new ArrayType(module.TypeSystem.Int32));
        var vLineWidth = new VariableDefinition(new ArrayType(module.TypeSystem.Single));
        var vLineCnt = new VariableDefinition(module.TypeSystem.Int32);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vCh = new VariableDefinition(module.TypeSystem.Int32);
        var vTagStart = new VariableDefinition(module.TypeSystem.Int32);
        var vMarkup = new VariableDefinition(markup);
        var vDrawable = new VariableDefinition(flags);
        var vLineAlign = new VariableDefinition(module.TypeSystem.Int32);
        var vPageCount = new VariableDefinition(module.TypeSystem.Int32);
        var vStyleHash = new VariableDefinition(module.TypeSystem.Int32);
        var vStyle = new VariableDefinition(style);
        var vWordGap = new VariableDefinition(module.TypeSystem.Single);
        var vTab = new VariableDefinition(module.TypeSystem.Single);
        var vOrigin = new VariableDefinition(module.TypeSystem.Single);
        var vPosition = new VariableDefinition(module.TypeSystem.Single);
        var vCell = new VariableDefinition(module.TypeSystem.Single);
        var vGlyph = new VariableDefinition(glyphTd);
        var vGlyphs = new VariableDefinition(new ArrayType(glyphTd));
        var vCharFonts = new VariableDefinition(new ArrayType(fontAssetTd));
        var vCharFont = new VariableDefinition(fontAssetTd);
        var vCharFi = new VariableDefinition(faceInfoTd);
        var vFontName = new VariableDefinition(module.TypeSystem.String);
        var vCharScale = new VariableDefinition(module.TypeSystem.Single);
        var vCharAtlasW = new VariableDefinition(module.TypeSystem.Single);
        var vCharAtlasH = new VariableDefinition(module.TypeSystem.Single);
        var vCharPad = new VariableDefinition(module.TypeSystem.Single);
        var vCurW = new VariableDefinition(module.TypeSystem.Single);
        var vMaxW = new VariableDefinition(module.TypeSystem.Single);
        var vAdv = new VariableDefinition(module.TypeSystem.Single);
        var vGap = new VariableDefinition(module.TypeSystem.Single);
        var vPendingGap = new VariableDefinition(module.TypeSystem.Single);
        var vBreakAt = new VariableDefinition(module.TypeSystem.Int32);
        var vBreakWidth = new VariableDefinition(module.TypeSystem.Single);
        var vBreakQuads = new VariableDefinition(module.TypeSystem.Int32);
        var vQuadCnt = new VariableDefinition(module.TypeSystem.Int32);
        var vVerts = new VariableDefinition(new ArrayType(vec3Type));
        var vUv0 = new VariableDefinition(new ArrayType(vec2Type));
        var vUv2 = new VariableDefinition(new ArrayType(vec2Type));
        var vCols = new VariableDefinition(new ArrayType(col32Type));
        var vQuadFonts = new VariableDefinition(objArray);
        var vUsedFonts = new VariableDefinition(objArray);
        var vSubTris = new VariableDefinition(intJagged);
        var vSubCnt = new VariableDefinition(module.TypeSystem.Int32);
        var vSubMats = new VariableDefinition(matArrayType);
        var vSubMat = new VariableDefinition(matType);
        var vQi = new VariableDefinition(module.TypeSystem.Int32);
        var vLineIdx = new VariableDefinition(module.TypeSystem.Int32);
        var vPenX = new VariableDefinition(module.TypeSystem.Single);
        var vPenY = new VariableDefinition(module.TypeSystem.Single);
        var vX0 = new VariableDefinition(module.TypeSystem.Single);
        var vX1 = new VariableDefinition(module.TypeSystem.Single);
        var vY0 = new VariableDefinition(module.TypeSystem.Single);
        var vY1 = new VariableDefinition(module.TypeSystem.Single);
        var vU0 = new VariableDefinition(module.TypeSystem.Single);
        var vU1 = new VariableDefinition(module.TypeSystem.Single);
        var vV0 = new VariableDefinition(module.TypeSystem.Single);
        var vV1 = new VariableDefinition(module.TypeSystem.Single);
        var vVi = new VariableDefinition(module.TypeSystem.Int32);
        var vUv2Val = new VariableDefinition(vec2Type);
        var vCr = new VariableDefinition(getCanvasRen.ReturnType);
        var vMf = new VariableDefinition(getMeshFilter.ReturnType);

        foreach (var v in new[] {
            vText, vLen, vFont, vDict, vFi, vMesh, vScale, vLineH, vAtlasW, vAtlasH, vPad,
            vRect, vXMin, vXMax, vYMin, vYMax, vCol32, vAlign, vHAlign, vVAlign,
            vChars, vCharCnt, vLineStart, vLineEnd, vLineWidth, vLineCnt,
            vI, vCh, vTagStart, vMarkup, vStyleHash, vStyle, vWordGap, vTab, vOrigin, vPosition, vCell,
            vGlyph, vGlyphs, vCharFonts, vCharFont, vCharFi, vFontName, vCharScale, vCharAtlasW, vCharAtlasH, vCharPad,
            vCurW, vMaxW, vAdv, vQuadCnt, vGap, vPendingGap,
            vBreakAt, vBreakWidth, vBreakQuads,
            vVerts, vUv0, vUv2, vCols, vQuadFonts, vUsedFonts, vSubTris, vSubCnt, vSubMats, vSubMat,
            vQi, vLineIdx, vPenX, vPenY,
            vX0, vX1, vY0, vY1, vU0, vU1, vV0, vV1, vVi, vUv2Val, vCr, vMf, vPageCount, vDrawable, vLineAlign })
            helper.Body.Variables.Add(v);

        ILProcessor il = helper.Body.GetILProcessor();

        Instruction done = il.Create(OpCodes.Ldarg_0);
        Instruction clearAndReturn = il.Create(OpCodes.Ldloc, vMesh);
        Instruction assignTarget = il.Create(OpCodes.Nop);

        // self.m_havePropertiesChanged = false;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, fHaveChanged);

        // Ensure mesh exists
        Instruction haveMesh = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fMesh);
        il.Emit(OpCodes.Stloc, vMesh);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, uObjNeq);
        il.Emit(OpCodes.Brtrue, haveMesh);
        il.Emit(OpCodes.Newobj, meshCtor);
        il.Emit(OpCodes.Stloc, vMesh);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Stfld, fMesh);

        // Check fontAsset and text
        il.Append(haveMesh);
        il.Emit(OpCodes.Ldfld, fFontAsset);
        il.Emit(OpCodes.Stloc, vFont);
        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, uObjEq);
        il.Emit(OpCodes.Brtrue, clearAndReturn);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fText);
        il.Emit(OpCodes.Stloc, vText);
        il.Emit(OpCodes.Ldloc, vText);
        il.Emit(OpCodes.Brfalse, clearAndReturn);
        il.Emit(OpCodes.Ldloc, vText);
        il.Emit(OpCodes.Callvirt, strGetLen);
        il.Emit(OpCodes.Stloc, vLen);
        il.Emit(OpCodes.Ldloc, vLen);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, clearAndReturn);

        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Callvirt, getCharDict);
        il.Emit(OpCodes.Stloc, vDict);
        il.Emit(OpCodes.Ldloc, vDict);
        il.Emit(OpCodes.Brfalse, clearAndReturn);

        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Callvirt, getFaceInfo);
        il.Emit(OpCodes.Stloc, vFi);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Brfalse, clearAndReturn);

        // fontScale = (m_fontSize / max(1f, fi.PointSize)) * (isUGUI ? 1f : 0.1f)
        Instruction psOk = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiPointSize);
        il.Emit(OpCodes.Ldc_R4, 0.1f);
        il.Emit(OpCodes.Bgt, psOk);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Stloc, vScale);
        Instruction afterPs = il.Create(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Br, afterPs);

        il.Append(psOk);
        il.Emit(OpCodes.Ldfld, fFontSize);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiPointSize);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vScale);

        il.Append(afterPs);
        Instruction afterWorldScale = il.Create(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Brtrue, afterWorldScale);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Ldc_R4, 0.1f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vScale);

        // Spacing is in font units, just like the glyph metrics.
        il.Append(afterWorldScale);
        il.Emit(OpCodes.Ldfld, fiLineH);
        Instruction lhOk = il.Create(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldc_R4, 0.1f);
        il.Emit(OpCodes.Bgt, lhOk);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiPointSize);
        il.Emit(OpCodes.Ldc_R4, 1.2f);
        il.Emit(OpCodes.Mul);
        Instruction lhMul = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Br, lhMul);
        il.Append(lhOk);
        il.Emit(OpCodes.Ldfld, fiLineH);
        il.Append(lhMul);
        il.Emit(OpCodes.Ldfld, fLineSpace);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vLineH);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fWordSpace);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vWordGap);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiTab);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vTab);

        // atlasW, atlasH, pad
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiAtlasW);
        il.Emit(OpCodes.Stloc, vAtlasW);
        Instruction awOk = il.Create(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldloc, vAtlasW);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Bge, awOk);
        il.Emit(OpCodes.Ldc_R4, 512f);
        il.Emit(OpCodes.Stloc, vAtlasW);

        il.Append(awOk);
        il.Emit(OpCodes.Ldfld, fiAtlasH);
        il.Emit(OpCodes.Stloc, vAtlasH);
        Instruction ahOk = il.Create(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldloc, vAtlasH);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Bge, ahOk);
        il.Emit(OpCodes.Ldc_R4, 512f);
        il.Emit(OpCodes.Stloc, vAtlasH);

        // pad = (fontAssetType == 2 [SDF] && fi.Padding > 0) ? fi.Padding : 0f
        il.Append(ahOk);
        il.Emit(OpCodes.Ldfld, fiPad);
        il.Emit(OpCodes.Stloc, vPad);
        Instruction padOk = il.Create(OpCodes.Ldarg_0);
        if (fFontAssetType != null)
        {
            il.Emit(OpCodes.Ldloc, vFont);
            il.Emit(OpCodes.Ldfld, fFontAssetType);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Beq, padOk);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stloc, vPad);
        }

        // Rect bounds with margins
        il.Append(padOk);
        il.Emit(OpCodes.Callvirt, getRectTrans);
        il.Emit(OpCodes.Callvirt, rtGetRect);
        il.Emit(OpCodes.Stloc, vRect);

        il.Emit(OpCodes.Ldloca, vRect);
        il.Emit(OpCodes.Call, rectGetX);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMargin);
        il.Emit(OpCodes.Ldfld, vec4X);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vXMin);

        il.Emit(OpCodes.Ldloca, vRect);
        il.Emit(OpCodes.Call, rectGetX);
        il.Emit(OpCodes.Ldloca, vRect);
        il.Emit(OpCodes.Call, rectGetW);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMargin);
        il.Emit(OpCodes.Ldfld, vec4Z);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vXMax);

        il.Emit(OpCodes.Ldloca, vRect);
        il.Emit(OpCodes.Call, rectGetY);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMargin);
        il.Emit(OpCodes.Ldfld, vec4W);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vYMin);

        il.Emit(OpCodes.Ldloca, vRect);
        il.Emit(OpCodes.Call, rectGetY);
        il.Emit(OpCodes.Ldloca, vRect);
        il.Emit(OpCodes.Call, rectGetH);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, fMargin);
        il.Emit(OpCodes.Ldfld, vec4Y);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vYMax);

        il.Emit(OpCodes.Ldloc, vXMax);
        il.Emit(OpCodes.Ldloc, vXMin);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vMaxW);

        // Color32 and alignment
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fFontColor);
        il.Emit(OpCodes.Call, colToCol32);
        il.Emit(OpCodes.Stloc, vCol32);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fAlign);
        il.Emit(OpCodes.Stloc, vAlign);
        il.Emit(OpCodes.Ldloc, vAlign);
        il.Emit(OpCodes.Ldc_I4, 0x3F);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Stloc, vHAlign);
        il.Emit(OpCodes.Ldloc, vAlign);
        il.Emit(OpCodes.Ldc_I4, 0xFF00);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Stloc, vVAlign);

        // Page mode retains all lines until wrapping has established the
        // actual page count. Keep the backing text untouched across turns.
        Instruction beginText = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, overflow);
        il.Emit(OpCodes.Ldc_I4, pageMode);
        il.Emit(OpCodes.Bne_Un, beginText);
        il.Emit(OpCodes.Ldloc, vText);
        il.Emit(OpCodes.Call, pageBreaks);
        il.Emit(OpCodes.Stloc, vText);
        il.Emit(OpCodes.Ldloc, vText);
        il.Emit(OpCodes.Callvirt, strGetLen);
        il.Emit(OpCodes.Stloc, vLen);
        il.Emit(OpCodes.Ldloc, vLen);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Boolean);
        il.Emit(OpCodes.Stloc, vDrawable);
        il.Append(beginText);

        // Pass 1: strip <...> rich text tags into vChars[0..vCharCnt-1]
        il.Emit(OpCodes.Ldloc, vLen);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Int32);
        il.Emit(OpCodes.Stloc, vChars);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vCharCnt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vTagStart);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);

        Instruction p1Cond = il.Create(OpCodes.Ldloc, vI);
        Instruction p1Body = il.Create(OpCodes.Ldloc, vText);
        Instruction p1Next = il.Create(OpCodes.Ldloc, vI);
        Instruction p1NotInTag = il.Create(OpCodes.Ldloc, vCh);
        Instruction p1StoreChar = il.Create(OpCodes.Ldloc, vCh);

        il.Emit(OpCodes.Br, p1Cond);
        il.Append(p1Body);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, strGetChars);
        il.Emit(OpCodes.Stloc, vCh);

        // Allocate markup state only when a complete tag is encountered.
        // The one-based tag offset doubles as the in-tag flag.
        il.Emit(OpCodes.Ldloc, vTagStart);
        il.Emit(OpCodes.Brfalse, p1NotInTag);
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Ldc_I4, (int)'>');
        il.Emit(OpCodes.Bne_Un, p1Next);
        Instruction haveMarkup = il.Create(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Brtrue, haveMarkup);
        il.Emit(OpCodes.Ldloc, vLen);
        il.Emit(OpCodes.Ldloc, vCol32);
        il.Emit(OpCodes.Ldloc, vTab);
        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Ldfld, tabSize);
        il.Emit(OpCodes.Newobj, markupCtor);
        il.Emit(OpCodes.Stloc, vMarkup);
        il.Append(haveMarkup);
        il.Emit(OpCodes.Ldloc, vText);
        il.Emit(OpCodes.Ldloc, vTagStart);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Callvirt, readTag);
        il.Emit(OpCodes.Stloc, vStyleHash);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vTagStart);
        il.Emit(OpCodes.Ldloc, vStyleHash);
        il.Emit(OpCodes.Brfalse, p1Next);
        il.Emit(OpCodes.Call, getSheet);
        il.Emit(OpCodes.Brfalse, p1Next);
        il.Emit(OpCodes.Ldloc, vStyleHash);
        il.Emit(OpCodes.Call, getStyle);
        il.Emit(OpCodes.Stloc, vStyle);
        il.Emit(OpCodes.Ldloc, vStyle);
        il.Emit(OpCodes.Brfalse, p1Next);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Ldloc, vStyle);
        il.Emit(OpCodes.Callvirt, getDefinition);
        il.Emit(OpCodes.Callvirt, applyStyle);
        il.Emit(OpCodes.Br, p1Next);

        // if (ch == '<') { inTag = true; continue; }
        il.Append(p1NotInTag);
        il.Emit(OpCodes.Ldc_I4, (int)'<');
        il.Emit(OpCodes.Bne_Un, p1StoreChar);
        il.Emit(OpCodes.Ldloc, vText);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Call, isTagStart);
        il.Emit(OpCodes.Brfalse, p1StoreChar);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vTagStart);
        il.Emit(OpCodes.Br, p1Next);

        // if (ch == '\r') continue; vChars[vCharCnt++] = ch;
        il.Append(p1StoreChar);
        il.Emit(OpCodes.Ldc_I4, (int)'\r');
        il.Emit(OpCodes.Beq, p1Next);

        // Apply casing to visible characters before both line measurement and
        // glyph lookup. Leave the localized source and rich text tags intact.
        Instruction storeCode = il.Create(OpCodes.Ldloc, vChars);
        foreach (int flag in new[] { upperCase, lowerCase })
        {
            var convert = new MethodReference(flag == upperCase ? "ToUpperInvariant" : "ToLowerInvariant",
                module.TypeSystem.Char, module.TypeSystem.Char);
            convert.Parameters.Add(new ParameterDefinition(module.TypeSystem.Char));
            Instruction nextStyle = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fontStyle);
            il.Emit(OpCodes.Ldc_I4, flag);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, nextStyle);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Call, convert);
            il.Emit(OpCodes.Stloc, vCh);
            il.Emit(OpCodes.Br, storeCode);
            il.Append(nextStyle);
        }
        il.Append(storeCode);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Stelem_I4);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vCharCnt);

        il.Append(p1Next);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(p1Cond);
        il.Emit(OpCodes.Ldloc, vLen);
        il.Emit(OpCodes.Blt, p1Body);

        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, clearAndReturn);

        // Pass 2: measure the full layout but count quads only for the visible prefix.
        // TMP stores character spacing in font units. Measure one gap between
        // adjacent glyphs, excluding the trailing gap from centered text.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fCharSpace);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vGap);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Int32);
        il.Emit(OpCodes.Stloc, vLineStart);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Int32);
        il.Emit(OpCodes.Stloc, vLineEnd);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Single);
        il.Emit(OpCodes.Stloc, vLineWidth);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Newarr, glyphTd);
        il.Emit(OpCodes.Stloc, vGlyphs);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Newarr, fontAssetTd);
        il.Emit(OpCodes.Stloc, vCharFonts);

        il.Emit(OpCodes.Ldloc, vLineStart);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stelem_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vLineCnt);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stloc, vCurW);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vQuadCnt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);

        Instruction p2Cond = il.Create(OpCodes.Ldloc, vI);
        Instruction p2Body = il.Create(OpCodes.Ldloc, vChars);
        Instruction p2Next = il.Create(OpCodes.Ldloc, vI);
        Instruction p2NotNl = il.Create(OpCodes.Nop);
        Instruction finishLine = il.Create(OpCodes.Ldloc, vLineEnd);
        Instruction p2AfterWrap = il.Create(OpCodes.Ldloc, vCurW);

        il.Emit(OpCodes.Br, p2Cond);
        il.Append(p2Body);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Stloc, vCh);

        // if (ch == '\n') finish current line and start next at i+1
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Ldc_I4, (int)'\n');
        il.Emit(OpCodes.Beq, finishLine);
        il.Emit(OpCodes.Ldloc, vDrawable);
        il.Emit(OpCodes.Brfalse, p2NotNl);
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Ldc_I4, (int)'\f');
        il.Emit(OpCodes.Bne_Un, p2NotNl);
        il.Append(finishLine);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Stelem_I4);
        il.Emit(OpCodes.Ldloc, vLineWidth);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldloc, vCurW);
        il.Emit(OpCodes.Stelem_R4);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vLineCnt);
        il.Emit(OpCodes.Ldloc, vLineStart);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stelem_I4);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stloc, vCurW);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stloc, vPendingGap);
        il.Emit(OpCodes.Br, p2Next);

        // A <pos=...%> tag overrides the advance from the preceding glyph.
        // Measure relative to the line start, then draw from its aligned origin.
        Action<bool> applyLayout = drawing =>
        {
            Instruction skip = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldloc, vMarkup);
            il.Emit(OpCodes.Brfalse, skip);
            il.Emit(OpCodes.Ldloc, vMarkup);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Callvirt, cellAt);
            il.Emit(OpCodes.Stloc, vCell);
            il.Emit(OpCodes.Ldloc, vMarkup);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Ldloc, vMaxW);
            il.Emit(OpCodes.Ldloca, vPosition);
            il.Emit(OpCodes.Callvirt, tryPosition);
            il.Emit(OpCodes.Brfalse, skip);
            il.Emit(OpCodes.Ldloc, vPosition);
            if (drawing)
            {
                il.Emit(OpCodes.Ldloc, vOrigin);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, vPenX);
            }
            else
            {
                il.Emit(OpCodes.Stloc, vCurW);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stloc, vPendingGap);
            }
            il.Append(skip);
        };
        il.Append(p2NotNl);
        applyLayout(false);

        // Advance to a tab stop without requiring a tab glyph in the atlas.
        Instruction measureGlyph = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Ldc_I4, (int)'\t');
        il.Emit(OpCodes.Bne_Un, measureGlyph);
        il.Emit(OpCodes.Ldloc, vCurW);
        il.Emit(OpCodes.Ldloc, vPendingGap);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vTab);
        il.Emit(OpCodes.Call, nextTab);
        il.Emit(OpCodes.Stloc, vCurW);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Stloc, vPendingGap);
        il.Emit(OpCodes.Br, p2Next);

        il.Append(measureGlyph);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, vFontName);
        Instruction haveFontName = il.Create(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Brfalse, haveFontName);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, fontAt);
        il.Emit(OpCodes.Stloc, vFontName);
        il.Append(haveFontName);
        il.Emit(OpCodes.Ldloc, vFontName);
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Ldloca, vCharFont);
        il.Emit(OpCodes.Call, mResolveGlyph);
        il.Emit(OpCodes.Stloc, vGlyph);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Brfalse, p2Next);
        il.Emit(OpCodes.Ldloc, vGlyphs);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ldloc, vCharFonts);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Stelem_Ref);

        // Compute scale for the resolved font (fast path when it is the primary font).
        Instruction p2ScaleOther = il.Create(OpCodes.Ldloc, vCharFont);
        Instruction p2HaveScale = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Bne_Un, p2ScaleOther);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Stloc, vCharScale);
        il.Emit(OpCodes.Br, p2HaveScale);
        il.Append(p2ScaleOther);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fFontSize);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, mFontScale);
        il.Emit(OpCodes.Stloc, vCharScale);
        il.Append(p2HaveScale);

        // A nonzero monospace cell replaces the usual advance in both passes.
        Instruction measureNormal = il.Create(OpCodes.Ldloc, vGlyph);
        Instruction storeAdvance = il.Create(OpCodes.Stloc, vAdv);
        il.Emit(OpCodes.Ldloc, vCell);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, measureNormal);
        il.Emit(OpCodes.Ldloc, vCell);
        il.Emit(OpCodes.Br, storeAdvance);
        il.Append(measureNormal);
        il.Emit(OpCodes.Ldfld, gXAdv);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Append(storeAdvance);
        Action<VariableDefinition> addWordGap = pen =>
        {
            Instruction skip = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4, (int)' ');
            il.Emit(OpCodes.Bne_Un, skip);
            il.Emit(OpCodes.Ldloc, pen);
            il.Emit(OpCodes.Ldloc, vWordGap);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, pen);
            il.Append(skip);
        };
        addWordGap(vAdv);

        // Wrap before adding the next glyph and its leading gap.
        if (fWrap != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fWrap);
            il.Emit(OpCodes.Brfalse, p2AfterWrap);
            il.Emit(OpCodes.Ldloc, vMaxW);
            il.Emit(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ble_Un, p2AfterWrap);
            il.Emit(OpCodes.Ldloc, vCurW);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Ble_Un, p2AfterWrap);

            // A space can be consumed like a newline if the next word overflows.
            // Save the width without the delimiter, including no trailing gap.
            Instruction checkWidth = il.Create(OpCodes.Ldloc, vCurW);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Ldc_I4, (int)' ');
            il.Emit(OpCodes.Bne_Un, checkWidth);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Stloc, vBreakAt);
            il.Emit(OpCodes.Ldloc, vCurW);
            il.Emit(OpCodes.Stloc, vBreakWidth);
            il.Emit(OpCodes.Ldloc, vQuadCnt);
            il.Emit(OpCodes.Stloc, vBreakQuads);
            il.Emit(OpCodes.Br, p2AfterWrap);

            il.Append(checkWidth);
            il.Emit(OpCodes.Ldloc, vPendingGap);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, vAdv);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, vMaxW);
            il.Emit(OpCodes.Ble_Un, p2AfterWrap);

            // Re-measure the word on its own line. A stale delimiter from an
            // earlier line, a CJK ideograph/kana, or an overlong word falls back to a glyph break.
            Instruction breakGlyph = il.Create(OpCodes.Ldloc, vLineEnd);
            il.Emit(OpCodes.Ldloc, vCh);
            il.Emit(OpCodes.Call, isCjkBreak);
            il.Emit(OpCodes.Brtrue, breakGlyph);
            il.Emit(OpCodes.Ldloc, vBreakAt);
            il.Emit(OpCodes.Ldloc, vLineStart);
            il.Emit(OpCodes.Ldloc, vLineCnt);
            il.Emit(OpCodes.Ldelem_I4);
            il.Emit(OpCodes.Ble, breakGlyph);
            il.Emit(OpCodes.Ldloc, vBreakAt);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Ldloc, vBreakWidth);
            il.Emit(OpCodes.Stloc, vCurW);
            il.Emit(OpCodes.Ldloc, vBreakQuads);
            il.Emit(OpCodes.Stloc, vQuadCnt);
            il.Emit(OpCodes.Br, finishLine);

            il.Append(breakGlyph);
            il.Emit(OpCodes.Ldloc, vLineCnt);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Stelem_I4);
            il.Emit(OpCodes.Ldloc, vLineWidth);
            il.Emit(OpCodes.Ldloc, vLineCnt);
            il.Emit(OpCodes.Ldloc, vCurW);
            il.Emit(OpCodes.Stelem_R4);
            il.Emit(OpCodes.Ldloc, vLineCnt);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vLineCnt);
            il.Emit(OpCodes.Ldloc, vLineStart);
            il.Emit(OpCodes.Ldloc, vLineCnt);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Stelem_I4);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stloc, vCurW);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stloc, vPendingGap);
        }

        il.Append(p2AfterWrap);
        il.Emit(OpCodes.Ldloc, vPendingGap);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vAdv);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vCurW);
        il.Emit(OpCodes.Ldloc, vGap);
        il.Emit(OpCodes.Stloc, vPendingGap);

        // Page mode applies both visibility limits relative to the selected
        // page. Ordinary text keeps its original typewriter prefix.
        var testInk = il.Create(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Ldloc, vDrawable);
        il.Emit(OpCodes.Brtrue, testInk);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, maxLines);
        il.Emit(OpCodes.Bge, p2Next);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, maxChars);
        il.Emit(OpCodes.Bge, p2Next);
        il.Append(testInk);
        il.Emit(OpCodes.Call, isInvisible);
        il.Emit(OpCodes.Brtrue, p2Next);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gW);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, p2Next);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gH);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, p2Next);
        var countInk = il.Create(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Ldloc, vDrawable);
        il.Emit(OpCodes.Brfalse, countInk);
        il.Emit(OpCodes.Ldloc, vDrawable);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stelem_I1);
        il.Append(countInk);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vQuadCnt);

        il.Append(p2Next);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(p2Cond);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Blt, p2Body);

        // Close last line
        il.Emit(OpCodes.Ldloc, vLineEnd);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldloc, vCharCnt);
        il.Emit(OpCodes.Stelem_I4);
        il.Emit(OpCodes.Ldloc, vLineWidth);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldloc, vCurW);
        il.Emit(OpCodes.Stelem_R4);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vLineCnt);

        var checkQuads = il.Create(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Ldloc, vDrawable);
        il.Emit(OpCodes.Brfalse, checkQuads);
        foreach (var v in new[] { vChars, vLineStart, vLineEnd, vLineWidth, vDrawable })
            il.Emit(OpCodes.Ldloc, v);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, pageToDisplay);
        il.Emit(OpCodes.Ldloc, vYMax);
        il.Emit(OpCodes.Ldloc, vYMin);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldloc, vLineH);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, maxChars);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, maxLines);
        il.Emit(OpCodes.Ldloca, vCharCnt);
        il.Emit(OpCodes.Ldloca, vLineCnt);
        il.Emit(OpCodes.Ldloca, vQuadCnt);
        il.Emit(OpCodes.Call, selectPage);
        il.Emit(OpCodes.Stloc, vPageCount);
        il.Append(checkQuads);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, clearAndReturn);

        // Allocate mesh arrays
        il.Emit(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Newarr, vec3Type);
        il.Emit(OpCodes.Stloc, vVerts);

        il.Emit(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Newarr, vec2Type);
        il.Emit(OpCodes.Stloc, vUv0);

        il.Emit(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Newarr, vec2Type);
        il.Emit(OpCodes.Stloc, vUv2);

        il.Emit(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Newarr, col32Type);
        il.Emit(OpCodes.Stloc, vCols);

        il.Emit(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Object);
        il.Emit(OpCodes.Stloc, vQuadFonts);

        // Compute initial baseline penY from vVAlign:
        // Top (256): yMax - fi.Ascender * scale
        // Bottom (1024): yMin + (lineCnt - 1) * lineH - fi.Descender * scale
        // Otherwise (Middle/Baseline/etc.): (yMin + yMax) * 0.5f + ((lineCnt - 1) * lineH - (fi.Ascender + fi.Descender) * scale) * 0.5f
        Instruction vAlignBot = il.Create(OpCodes.Ldloc, vVAlign);
        Instruction vAlignMid = il.Create(OpCodes.Ldloc, vYMin);
        Instruction afterVAlign = il.Create(OpCodes.Ldc_I4_0);

        il.Emit(OpCodes.Ldloc, vVAlign);
        il.Emit(OpCodes.Ldc_I4, 256);
        il.Emit(OpCodes.Bne_Un, vAlignBot);
        il.Emit(OpCodes.Ldloc, vYMax);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiAsc);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vPenY);
        il.Emit(OpCodes.Br, afterVAlign);

        il.Append(vAlignBot);
        il.Emit(OpCodes.Ldc_I4, 1024);
        il.Emit(OpCodes.Bne_Un, vAlignMid);
        il.Emit(OpCodes.Ldloc, vYMin);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldloc, vLineH);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiDesc);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vPenY);
        il.Emit(OpCodes.Br, afterVAlign);

        il.Append(vAlignMid);
        il.Emit(OpCodes.Ldloc, vYMax);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_R4, 0.5f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldloc, vLineH);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiAsc);
        il.Emit(OpCodes.Ldloc, vFi);
        il.Emit(OpCodes.Ldfld, fiDesc);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0.5f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vPenY);

        // Pass 3: emit quads per line
        il.Append(afterVAlign);
        il.Emit(OpCodes.Stloc, vQi);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vLineIdx);

        Instruction lineCond = il.Create(OpCodes.Ldloc, vLineIdx);
        Instruction lineBody = il.Create(OpCodes.Ldloc, vHAlign);
        Instruction hCenter = il.Create(OpCodes.Ldloc, vLineAlign);
        Instruction hLeft = il.Create(OpCodes.Ldloc, vXMin);
        Instruction startLineChars = il.Create(OpCodes.Ldloc, vPenX);
        Instruction charCond = il.Create(OpCodes.Ldloc, vI);
        Instruction charBody = il.Create(OpCodes.Ldloc, vChars);
        Instruction charAdv = il.Create(OpCodes.Ldloc, vPenX);
        Instruction charNext = il.Create(OpCodes.Ldloc, vI);

        il.Emit(OpCodes.Br, lineCond);

        // Compute penX from hAlign (4=Right, 2/32=Center, else Left)
        il.Append(lineBody);
        il.Emit(OpCodes.Stloc, vLineAlign);
        var haveAlignment = il.Create(OpCodes.Ldloc, vLineAlign);
        il.Emit(OpCodes.Ldloc, vDrawable);
        il.Emit(OpCodes.Brfalse, haveAlignment);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Brfalse, haveAlignment);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Ldloc, vLineStart);
        il.Emit(OpCodes.Ldloc, vLineIdx);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Ldloc, vHAlign);
        il.Emit(OpCodes.Callvirt, alignmentAt);
        il.Emit(OpCodes.Stloc, vLineAlign);
        il.Append(haveAlignment);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Bne_Un, hCenter);
        il.Emit(OpCodes.Ldloc, vXMax);
        il.Emit(OpCodes.Ldloc, vLineWidth);
        il.Emit(OpCodes.Ldloc, vLineIdx);
        il.Emit(OpCodes.Ldelem_R4);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vPenX);
        il.Emit(OpCodes.Br, startLineChars);

        il.Append(hCenter);
        il.Emit(OpCodes.Ldc_I4, 34); // Center (2) | GeoAligned (32)
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brfalse, hLeft);
        il.Emit(OpCodes.Ldloc, vXMin);
        il.Emit(OpCodes.Ldloc, vXMax);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vLineWidth);
        il.Emit(OpCodes.Ldloc, vLineIdx);
        il.Emit(OpCodes.Ldelem_R4);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0.5f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vPenX);
        il.Emit(OpCodes.Br, startLineChars);

        il.Append(hLeft);
        il.Emit(OpCodes.Stloc, vPenX);

        il.Append(startLineChars);
        il.Emit(OpCodes.Stloc, vOrigin);
        il.Emit(OpCodes.Ldloc, vLineStart);
        il.Emit(OpCodes.Ldloc, vLineIdx);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, charCond);

        il.Append(charBody);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Stloc, vCh);
        Instruction placeGlyph = il.Create(OpCodes.Nop);
        applyLayout(true);
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Ldc_I4, (int)'\t');
        il.Emit(OpCodes.Bne_Un, placeGlyph);
        il.Emit(OpCodes.Ldloc, vPenX);
        il.Emit(OpCodes.Ldloc, vOrigin);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldloc, vTab);
        il.Emit(OpCodes.Call, nextTab);
        il.Emit(OpCodes.Ldloc, vOrigin);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vPenX);
        il.Emit(OpCodes.Br, charNext);
        il.Append(placeGlyph);
        il.Emit(OpCodes.Ldloc, vGlyphs);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, vGlyph);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Brfalse, charNext);
        il.Emit(OpCodes.Ldloc, vCharFonts);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, vCharFont);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Brfalse, charNext);

        // Select font-specific metrics (scale, atlas size, padding).
        Instruction p3OtherFont = il.Create(OpCodes.Ldloc, vCharFont);
        Instruction p3HaveMetrics = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Bne_Un, p3OtherFont);
        il.Emit(OpCodes.Ldloc, vScale);
        il.Emit(OpCodes.Stloc, vCharScale);
        il.Emit(OpCodes.Ldloc, vAtlasW);
        il.Emit(OpCodes.Stloc, vCharAtlasW);
        il.Emit(OpCodes.Ldloc, vAtlasH);
        il.Emit(OpCodes.Stloc, vCharAtlasH);
        il.Emit(OpCodes.Ldloc, vPad);
        il.Emit(OpCodes.Stloc, vCharPad);
        il.Emit(OpCodes.Br, p3HaveMetrics);

        il.Append(p3OtherFont);
        il.Emit(OpCodes.Callvirt, getFaceInfo);
        il.Emit(OpCodes.Stloc, vCharFi);
        il.Emit(OpCodes.Ldloc, vCharFi);
        il.Emit(OpCodes.Brfalse, charNext);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fFontSize);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, mFontScale);
        il.Emit(OpCodes.Stloc, vCharScale);
        il.Emit(OpCodes.Ldloc, vCharFi);
        il.Emit(OpCodes.Ldfld, fiAtlasW);
        il.Emit(OpCodes.Stloc, vCharAtlasW);
        Instruction cAwOk = il.Create(OpCodes.Ldloc, vCharFi);
        il.Emit(OpCodes.Ldloc, vCharAtlasW);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Bge, cAwOk);
        il.Emit(OpCodes.Ldc_R4, 512f);
        il.Emit(OpCodes.Stloc, vCharAtlasW);
        il.Append(cAwOk);
        il.Emit(OpCodes.Ldfld, fiAtlasH);
        il.Emit(OpCodes.Stloc, vCharAtlasH);
        Instruction cAhOk = il.Create(OpCodes.Ldloc, vCharFi);
        il.Emit(OpCodes.Ldloc, vCharAtlasH);
        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Bge, cAhOk);
        il.Emit(OpCodes.Ldc_R4, 512f);
        il.Emit(OpCodes.Stloc, vCharAtlasH);
        il.Append(cAhOk);
        il.Emit(OpCodes.Ldfld, fiPad);
        il.Emit(OpCodes.Stloc, vCharPad);
        if (fFontAssetType != null)
        {
            il.Emit(OpCodes.Ldloc, vCharFont);
            il.Emit(OpCodes.Ldfld, fFontAssetType);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Beq, p3HaveMetrics);
            il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stloc, vCharPad);
        }
        il.Append(p3HaveMetrics);

        // If non-whitespace && glyph.width > 0 && glyph.height > 0 && vQi < vQuadCnt: emit quad
        il.Emit(OpCodes.Ldloc, vCh);
        il.Emit(OpCodes.Call, isInvisible);
        il.Emit(OpCodes.Brtrue, charAdv);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gW);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, charAdv);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gH);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, charAdv);
        il.Emit(OpCodes.Ldloc, vQi);
        il.Emit(OpCodes.Ldloc, vQuadCnt);
        il.Emit(OpCodes.Bge, charAdv);

        // Positions: x0 = penX + (g.xOffset - pad)*scale; y1 = penY + (g.yOffset + pad)*scale;
        //            x1 = x0 + (g.width + 2*pad)*scale; y0 = y1 - (g.height + 2*pad)*scale
        // Center the glyph's ink in a fixed-width cell, ignoring its side bearing.
        Instruction normalBearing = il.Create(OpCodes.Ldloc, vPenX);
        Instruction storeLeft = il.Create(OpCodes.Stloc, vX0);
        il.Emit(OpCodes.Ldloc, vCell);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, normalBearing);
        il.Emit(OpCodes.Ldloc, vPenX);
        il.Emit(OpCodes.Ldloc, vCell);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gW);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_R4, 0.5f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Br, storeLeft);
        il.Append(normalBearing);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gXOff);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Append(storeLeft);

        il.Emit(OpCodes.Ldloc, vX0);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gW);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Ldc_R4, 2f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vX1);

        il.Emit(OpCodes.Ldloc, vPenY);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gYOff);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vY1);

        il.Emit(OpCodes.Ldloc, vY1);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gH);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Ldc_R4, 2f);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vY0);

        // UVs (top-down TMP 1.x glyph.y):
        // u0 = (g.x - pad)/atlasW; u1 = (g.x + g.width + pad)/atlasW;
        // v1 (top) = 1f - (g.y - pad)/atlasH; v0 (bottom) = 1f - (g.y + g.height + pad)/atlasH;
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gX);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldloc, vCharAtlasW);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vU0);

        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gX);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gW);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharAtlasW);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vU1);

        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gY);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gH);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vCharAtlasH);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vV0);

        il.Emit(OpCodes.Ldc_R4, 1f);
        il.Emit(OpCodes.Ldloc, vGlyph);
        il.Emit(OpCodes.Ldfld, gY);
        il.Emit(OpCodes.Ldloc, vCharPad);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldloc, vCharAtlasH);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vV1);

        // uv2Val = new Vector2(0.5f, charScale); vi = qi * 4
        il.Emit(OpCodes.Ldc_R4, 0.5f);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Newobj, vec2Ctor);
        il.Emit(OpCodes.Stloc, vUv2Val);
        il.Emit(OpCodes.Ldloc, vQi);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Stloc, vVi);

        Instruction plain = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Brfalse, plain);
        il.Emit(OpCodes.Ldloc, vMarkup);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, colorAt);
        il.Emit(OpCodes.Stloc, vCol32);
        il.Append(plain);

        // Helper to emit vertex k (0=BL, 1=TL, 2=TR, 3=BR)
        Action<int, VariableDefinition, VariableDefinition, VariableDefinition, VariableDefinition> emitVert =
            (k, vx, vy, vu, vv) =>
            {
                il.Emit(OpCodes.Ldloc, vVerts);
                il.Emit(OpCodes.Ldloc, vVi);
                if (k > 0) { il.Emit(OpCodes.Ldc_I4, k); il.Emit(OpCodes.Add); }
                il.Emit(OpCodes.Ldloc, vx);
                il.Emit(OpCodes.Ldloc, vy);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Newobj, vec3Ctor);
                il.Emit(OpCodes.Stelem_Any, vec3Type);

                il.Emit(OpCodes.Ldloc, vUv0);
                il.Emit(OpCodes.Ldloc, vVi);
                if (k > 0) { il.Emit(OpCodes.Ldc_I4, k); il.Emit(OpCodes.Add); }
                il.Emit(OpCodes.Ldloc, vu);
                il.Emit(OpCodes.Ldloc, vv);
                il.Emit(OpCodes.Newobj, vec2Ctor);
                il.Emit(OpCodes.Stelem_Any, vec2Type);

                il.Emit(OpCodes.Ldloc, vUv2);
                il.Emit(OpCodes.Ldloc, vVi);
                if (k > 0) { il.Emit(OpCodes.Ldc_I4, k); il.Emit(OpCodes.Add); }
                il.Emit(OpCodes.Ldloc, vUv2Val);
                il.Emit(OpCodes.Stelem_Any, vec2Type);

                il.Emit(OpCodes.Ldloc, vCols);
                il.Emit(OpCodes.Ldloc, vVi);
                if (k > 0) { il.Emit(OpCodes.Ldc_I4, k); il.Emit(OpCodes.Add); }
                il.Emit(OpCodes.Ldloc, vCol32);
                il.Emit(OpCodes.Stelem_Any, col32Type);
            };
        emitVert(0, vX0, vY0, vU0, vV0); // BL
        emitVert(1, vX0, vY1, vU0, vV1); // TL
        emitVert(2, vX1, vY1, vU1, vV1); // TR
        emitVert(3, vX1, vY0, vU1, vV0); // BR

        // Record resolved font for submesh triangle grouping.
        il.Emit(OpCodes.Ldloc, vQuadFonts);
        il.Emit(OpCodes.Ldloc, vQi);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Ldloc, vQi);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vQi);

        // Advance penX
        il.Append(charAdv);
        Instruction advanceNormal = il.Create(OpCodes.Ldloc, vGlyph);
        Instruction addGap = il.Create(OpCodes.Ldloc, vGap);
        il.Emit(OpCodes.Ldloc, vCell);
        il.Emit(OpCodes.Ldc_R4, 0f);
        il.Emit(OpCodes.Ble_Un, advanceNormal);
        il.Emit(OpCodes.Ldloc, vCell);
        il.Emit(OpCodes.Br, addGap);
        il.Append(advanceNormal);
        il.Emit(OpCodes.Ldfld, gXAdv);
        il.Emit(OpCodes.Ldloc, vCharScale);
        il.Emit(OpCodes.Mul);
        il.Append(addGap);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vPenX);
        addWordGap(vPenX);

        il.Append(charNext);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(charCond);
        il.Emit(OpCodes.Ldloc, vLineEnd);
        il.Emit(OpCodes.Ldloc, vLineIdx);
        il.Emit(OpCodes.Ldelem_I4);
        il.Emit(OpCodes.Blt, charBody);

        // Next line
        il.Emit(OpCodes.Ldloc, vPenY);
        il.Emit(OpCodes.Ldloc, vLineH);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, vPenY);
        il.Emit(OpCodes.Ldloc, vLineIdx);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vLineIdx);

        il.Append(lineCond);
        il.Emit(OpCodes.Ldloc, vLineCnt);
        il.Emit(OpCodes.Blt, lineBody);

        // Group emitted quads into compact non-empty submeshes by resolved font.
        il.Emit(OpCodes.Ldloc, vQuadFonts);
        il.Emit(OpCodes.Ldloc, vQi);
        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Ldloca, vUsedFonts);
        il.Emit(OpCodes.Ldloca, vSubTris);
        il.Emit(OpCodes.Call, buildSubmeshes);
        il.Emit(OpCodes.Stloc, vSubCnt);
        il.Emit(OpCodes.Ldloc, vSubCnt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, clearAndReturn);

        // Upload mesh (single-submesh fast path or multi-submesh).
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Callvirt, meshClear);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Ldloc, vVerts);
        il.Emit(OpCodes.Callvirt, meshSetVerts);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Ldloc, vUv0);
        il.Emit(OpCodes.Callvirt, meshSetUv);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Ldloc, vUv2);
        il.Emit(OpCodes.Callvirt, meshSetUv2);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Ldloc, vCols);
        il.Emit(OpCodes.Callvirt, meshSetCols);

        Instruction multiSubUpload = il.Create(OpCodes.Ldloc, vMesh);
        Instruction afterTrisUpload = il.Create(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Ldloc, vSubCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Bne_Un, multiSubUpload);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Ldloc, vSubTris);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, meshSetTris);
        il.Emit(OpCodes.Br, afterTrisUpload);

        il.Append(multiSubUpload);
        il.Emit(OpCodes.Ldloc, vSubCnt);
        il.Emit(OpCodes.Callvirt, meshSetSubMeshCount);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        Instruction subTriCond = il.Create(OpCodes.Ldloc, vI);
        Instruction subTriBody = il.Create(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Br, subTriCond);
        il.Append(subTriBody);
        il.Emit(OpCodes.Ldloc, vSubTris);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, meshSetTrisSub);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(subTriCond);
        il.Emit(OpCodes.Ldloc, vSubCnt);
        il.Emit(OpCodes.Blt, subTriBody);

        il.Append(afterTrisUpload);
        il.Emit(OpCodes.Callvirt, meshRecalc);

        // Bind submesh materials (null when only primary font is used so normal single-material path runs).
        Instruction buildSubMats = il.Create(OpCodes.Ldloc, vSubCnt);
        Instruction applySubMats = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vSubCnt);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Bne_Un, buildSubMats);
        il.Emit(OpCodes.Ldloc, vUsedFonts);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Bne_Un, buildSubMats);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, fSubMats);
        il.Emit(OpCodes.Br, applySubMats);

        il.Append(buildSubMats);
        il.Emit(OpCodes.Newarr, matType);
        il.Emit(OpCodes.Stloc, vSubMats);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        Instruction smCond = il.Create(OpCodes.Ldloc, vI);
        Instruction smBody = il.Create(OpCodes.Ldloc, vUsedFonts);
        il.Emit(OpCodes.Br, smCond);
        il.Append(smBody);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Isinst, fontAssetTd);
        il.Emit(OpCodes.Stloc, vCharFont);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, vSubMat);
        Instruction smNotPrim = il.Create(OpCodes.Ldloc, vSubMat);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Ldloc, vFont);
        il.Emit(OpCodes.Bne_Un, smNotPrim);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSharedMat);
        il.Emit(OpCodes.Stloc, vSubMat);
        il.Append(smNotPrim);
        Instruction smCheckFallback = il.Create(OpCodes.Ldloc, vSubMat);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, uObjNeq);
        il.Emit(OpCodes.Brtrue, smCheckFallback);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, uObjEq);
        il.Emit(OpCodes.Brtrue, smCheckFallback);
        il.Emit(OpCodes.Ldloc, vCharFont);
        il.Emit(OpCodes.Ldfld, fAssetMat);
        il.Emit(OpCodes.Stloc, vSubMat);
        il.Append(smCheckFallback);
        Instruction smStore = il.Create(OpCodes.Ldloc, vSubMats);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, uObjNeq);
        il.Emit(OpCodes.Brtrue, smStore);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fSharedMat);
        il.Emit(OpCodes.Stloc, vSubMat);
        il.Append(smStore);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldloc, vSubMat);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(smCond);
        il.Emit(OpCodes.Ldloc, vSubCnt);
        il.Emit(OpCodes.Blt, smBody);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, vSubMats);
        il.Emit(OpCodes.Stfld, fSubMats);

        il.Append(applySubMats);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, mApplyMats);
        il.Emit(OpCodes.Br, assignTarget);

        // Empty / invalid font: clear mesh and reset custom/fallback material state
        il.Append(clearAndReturn);
        il.Emit(OpCodes.Callvirt, meshClear);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, fSubMats);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, mApplyMats);

        // The typewriter reads total counts even when it starts fully hidden.
        // InitLocals supplies zero counts on the empty-text path.
        il.Append(assignTarget);
        if (fTextInfo != null)
        {
            Instruction skipTi = il.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fTextInfo);
            il.Emit(OpCodes.Brfalse, skipTi);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fTextInfo);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldloc, vCharCnt);
            il.Emit(OpCodes.Stfld, tiCharCount);
            il.Emit(OpCodes.Ldloc, vLineCnt);
            il.Emit(OpCodes.Stfld, tiLineCount);
            // BookScreen consumes this count even on its blank cover.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, overflow);
            il.Emit(OpCodes.Ldc_I4, pageMode);
            il.Emit(OpCodes.Bne_Un, skipTi);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fTextInfo);
            il.Emit(OpCodes.Ldloc, vPageCount);
            il.Emit(OpCodes.Stfld, tiPageCount);
            il.Append(skipTi);
        }

        // Assign mesh to CanvasRenderer (UGUI) or MeshFilter (3D)
        il.Emit(OpCodes.Ldarg_1);
        Instruction do3d = il.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, do3d);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, tmpUgui);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, tmpUgui);
        il.Emit(OpCodes.Callvirt, getCanvasRen);
        il.Emit(OpCodes.Stloc, vCr);
        il.Emit(OpCodes.Ldloc, vCr);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, uObjEq);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldloc, vCr);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Callvirt, crSetMesh);
        il.Emit(OpCodes.Br, done);

        il.Append(do3d);
        il.Emit(OpCodes.Isinst, tmp3d);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, tmp3d);
        il.Emit(OpCodes.Callvirt, getMeshFilter);
        il.Emit(OpCodes.Stloc, vMf);
        il.Emit(OpCodes.Ldloc, vMf);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, uObjEq);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldloc, vMf);
        il.Emit(OpCodes.Ldloc, vMesh);
        il.Emit(OpCodes.Callvirt, mfSetMesh);

        il.Append(done);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        changed.Add(helper);

        int n = 0;
        MethodDefinition uguiGen = tmpUgui.Methods.FirstOrDefault(m => m.Name == "GenerateTextMesh" && m.HasBody);
        if (uguiGen != null)
        {
            uguiGen.Body = new MethodBody(uguiGen) { InitLocals = true };
            ILProcessor uil = uguiGen.Body.GetILProcessor();
            uil.Emit(OpCodes.Ldarg_0);
            uil.Emit(OpCodes.Ldc_I4_1);
            uil.Emit(OpCodes.Call, helper);
            uil.Emit(OpCodes.Ret);
            changed.Add(uguiGen);
            n++;
        }

        MethodDefinition t3dGen = tmp3d.Methods.FirstOrDefault(m => m.Name == "GenerateTextMesh" && m.HasBody);
        if (t3dGen != null)
        {
            t3dGen.Body = new MethodBody(t3dGen) { InitLocals = true };
            ILProcessor til = t3dGen.Body.GetILProcessor();
            til.Emit(OpCodes.Ldarg_0);
            til.Emit(OpCodes.Ldc_I4_0);
            til.Emit(OpCodes.Call, helper);
            til.Emit(OpCodes.Ret);
            changed.Add(t3dGen);
            n++;
        }

        // Guard UpdateMaterial on both renderers so Rebuild() / SetMaterialDirty()
        // preserves multi-submesh / fallback / <font=...> material bindings.
        Action<TypeDefinition, bool> hookUpdateMat = (td, isUgui) =>
        {
            MethodDefinition um = td.Methods.FirstOrDefault(m => m.Name == "UpdateMaterial" && m.HasBody && !m.HasParameters);
            if (um == null || um.Body.Instructions.Count == 0) return;
            Repairs.Cleanup.LongBranches(um.Body);
            Instruction first = um.Body.Instructions[0];
            ILProcessor uil = um.Body.GetILProcessor();
            uil.InsertBefore(first, uil.Create(OpCodes.Ldarg_0));
            uil.InsertBefore(first, uil.Create(OpCodes.Ldfld, fCustomMats));
            uil.InsertBefore(first, uil.Create(OpCodes.Brfalse, first));
            uil.InsertBefore(first, uil.Create(OpCodes.Ldarg_0));
            uil.InsertBefore(first, uil.Create(isUgui ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
            uil.InsertBefore(first, uil.Create(OpCodes.Call, mApplyMats));
            uil.InsertBefore(first, uil.Create(OpCodes.Ret));
            changed.Add(um);
            n++;
        };
        hookUpdateMat(tmpUgui, true);
        hookUpdateMat(tmp3d, false);

        if (hasStencilOwnership)
        {
            Action<string> hookReleaseMask = methodName =>
            {
                MethodDefinition lm = tmpUgui.Methods.FirstOrDefault(
                    m => m.Name == methodName && m.HasBody && !m.HasParameters);
                if (lm == null || lm.Body.Instructions.Count == 0) return;
                Repairs.Cleanup.LongBranches(lm.Body);
                Instruction first = lm.Body.Instructions[0];
                ILProcessor lil = lm.Body.GetILProcessor();
                lil.InsertBefore(first, lil.Create(OpCodes.Ldarg_0));
                lil.InsertBefore(first, lil.Create(OpCodes.Call, mReleaseMaskMats));
                changed.Add(lm);
                n++;
            };
            hookReleaseMask("OnDisable");
            hookReleaseMask("OnDestroy");
        }

        log.Add(Tag + " replaced TMPro.TextMeshPro{,UGUI}::GenerateTextMesh() with multi-font glyph mesh builder");
        return n;
    }

    static int RepairSirenixGlobalConfig(ModuleDefinition module, ISet<MethodDefinition> changed,
                                         List<string> log, List<string> errors)
    {
        TypeDefinition gc = module.GetType("Sirenix.Utilities.GlobalConfig`1");
        if (gc == null) return 0;
        MethodDefinition m = gc.Methods.FirstOrDefault(x => x.Name == "LoadInstanceIfAssetExists" && x.HasBody);
        if (m == null) return 0;
        // No-op when config asset is absent in player builds; lets UnitySerializationInitializer finish cleanly.
        m.Body = new MethodBody(m) { InitLocals = true };
        m.Body.GetILProcessor().Emit(OpCodes.Ret);
        changed.Add(m);
        log.Add(Tag + " repaired Sirenix.Utilities.GlobalConfig`1::LoadInstanceIfAssetExists()");
        return 1;
    }

    static int RepairLayoutSwitcherGetIcon(ModuleDefinition module, ISet<MethodDefinition> changed,
                                           List<string> log, List<string> errors)
    {
        TypeDefinition ls = module.GetType("LayoutSwitcher");
        TypeDefinition cce = module.GetType("ControllerConnectEvent");
        if (ls == null || cce == null) return 0;

        MethodDefinition m = ls.Methods.FirstOrDefault(
            x => x.Name == "GetIcon" && x.HasBody && x.Parameters.Count == 2);
        MethodDefinition mInit = ls.Methods.FirstOrDefault(x => x.Name == "Init" && x.Parameters.Count == 0);
        MethodDefinition mCleanup = ls.Methods.FirstOrDefault(x => x.Name == "nameCleanup" && x.Parameters.Count == 1);
        FieldDefinition fInit = ls.Fields.FirstOrDefault(f => f.Name == "init");
        FieldDefinition fKb = ls.Fields.FirstOrDefault(f => f.Name == "IconsKB");
        FieldDefinition fXb = ls.Fields.FirstOrDefault(f => f.Name == "IconsXB");
        FieldDefinition fDs = ls.Fields.FirstOrDefault(f => f.Name == "IconsDS");
        FieldDefinition fFb = ls.Fields.FirstOrDefault(f => f.Name == "FallBackIcon");
        FieldDefinition fCtrlType = cce.Fields.FirstOrDefault(f => f.Name == "controllerType");
        if (m == null || mInit == null || mCleanup == null || fInit == null ||
            fKb == null || fXb == null || fDs == null || fFb == null || fCtrlType == null)
            return 0;

        MethodReference strToLower = FindCall(m, "System.String System.String::ToLower()");
        MethodReference strEq = FindCall(m, "System.Boolean System.String::op_Equality(System.String,System.String)");
        MethodReference objGetName = FindCall(m, "System.String UnityEngine.Object::get_name()");
        if (strToLower == null || strEq == null || objGetName == null)
        {
            errors.Add(Tag + ": LayoutSwitcher::GetIcon missing string/Object call refs");
            return 0;
        }

        var listGit = fKb.FieldType as GenericInstanceType;
        if (listGit == null || listGit.GenericArguments.Count != 1) return 0;
        TypeReference spriteType = listGit.GenericArguments[0];
        var listCount = new MethodReference("get_Count", module.TypeSystem.Int32, listGit) { HasThis = true };
        var listTp = listGit.ElementType.GenericParameters.Count > 0
            ? listGit.ElementType.GenericParameters[0]
            : new GenericParameter("T", listGit.ElementType);
        if (listGit.ElementType.GenericParameters.Count == 0)
            listGit.ElementType.GenericParameters.Add(listTp);
        var listItem = new MethodReference("get_Item", listTp, listGit) { HasThis = true };
        listItem.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        // Rewrite LayoutSwitcher::GetIcon(bool keyboard, string name) cleanly without broken finally blocks:
        //   if (!init) Init();
        //   if (name == null) return FallBackIcon;
        //   string key = nameCleanup(name.ToLower());
        //   if (keyboard) search IconsKB;
        //   search (ControllerConnectEvent.controllerType == 0 ? IconsXB : IconsDS);
        //   return FallBackIcon;
        m.Body = new MethodBody(m) { InitLocals = true };
        var vKey = new VariableDefinition(module.TypeSystem.String);
        var vList = new VariableDefinition(listGit);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        var vSprite = new VariableDefinition(spriteType);
        m.Body.Variables.Add(vKey);
        m.Body.Variables.Add(vList);
        m.Body.Variables.Add(vI);
        m.Body.Variables.Add(vSprite);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction afterInit = il.Create(OpCodes.Ldarg_1);
        Instruction retFallback = il.Create(OpCodes.Ldsfld, fFb);
        Instruction checkCtrl = il.Create(OpCodes.Ldsfld, fCtrlType);
        Instruction useDs = il.Create(OpCodes.Ldsfld, fDs);
        Instruction searchCtrl = il.Create(OpCodes.Stloc, vList);

        // if (!init) Init();
        il.Emit(OpCodes.Ldsfld, fInit);
        il.Emit(OpCodes.Brtrue, afterInit);
        il.Emit(OpCodes.Call, mInit);

        // if (name == null) return FallBackIcon;
        il.Append(afterInit);
        il.Emit(OpCodes.Brfalse, retFallback);

        // key = nameCleanup(name.ToLower());
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, strToLower);
        il.Emit(OpCodes.Call, mCleanup);
        il.Emit(OpCodes.Stloc, vKey);

        Action<Instruction> emitSearchList = nextLabel =>
        {
            Instruction loopCond = il.Create(OpCodes.Ldloc, vI);
            Instruction loopBody = il.Create(OpCodes.Ldloc, vList);
            Instruction loopNext = il.Create(OpCodes.Ldloc, vI);

            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Brfalse, nextLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, vI);
            il.Emit(OpCodes.Br, loopCond);

            il.Append(loopBody);
            il.Emit(OpCodes.Ldloc, vI);
            il.Emit(OpCodes.Callvirt, listItem);
            il.Emit(OpCodes.Stloc, vSprite);
            il.Emit(OpCodes.Ldloc, vSprite);
            il.Emit(OpCodes.Brfalse, loopNext);
            il.Emit(OpCodes.Ldloc, vSprite);
            il.Emit(OpCodes.Callvirt, objGetName);
            il.Emit(OpCodes.Callvirt, strToLower);
            il.Emit(OpCodes.Ldloc, vKey);
            il.Emit(OpCodes.Call, strEq);
            il.Emit(OpCodes.Brfalse, loopNext);
            il.Emit(OpCodes.Ldloc, vSprite);
            il.Emit(OpCodes.Ret);

            il.Append(loopNext);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, vI);

            il.Append(loopCond);
            il.Emit(OpCodes.Ldloc, vList);
            il.Emit(OpCodes.Callvirt, listCount);
            il.Emit(OpCodes.Blt, loopBody);
        };

        // if (keyboard) search IconsKB
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, checkCtrl);
        il.Emit(OpCodes.Ldsfld, fKb);
        il.Emit(OpCodes.Stloc, vList);
        emitSearchList(checkCtrl);

        // search IconsXB (controllerType == 0) or IconsDS (else)
        il.Append(checkCtrl);
        il.Emit(OpCodes.Brtrue, useDs);
        il.Emit(OpCodes.Ldsfld, fXb);
        il.Emit(OpCodes.Br, searchCtrl);
        il.Append(useDs);
        il.Append(searchCtrl);
        emitSearchList(retFallback);

        il.Append(retFallback);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired LayoutSwitcher::GetIcon(bool, string)");
        return 1;
    }

    static int RepairPauseMenuShowControls(ModuleDefinition module, ISet<MethodDefinition> changed,
                                           List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("PauseMenuShowControls");
        if (td == null) { errors.Add(Tag + ": no type PauseMenuShowControls"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(
            x => x.Name == "GetActionForButton" && x.HasBody && x.Parameters.Count == 1);
        if (m == null) { errors.Add(Tag + ": no PauseMenuShowControls::GetActionForButton(int)"); return 0; }

        MethodReference getSource = FindCall(
            m, "Rewired.IControllerTemplateElementSource Rewired.IControllerTemplateElement::get_source()");
        MethodReference getFullTarget = FindCall(
            m, "Rewired.IControllerElementTarget Rewired.IControllerTemplateAxisSource::get_fullTarget()");
        if (getSource == null || getFullTarget == null)
        {
            errors.Add(Tag + ": PauseMenuShowControls::GetActionForButton missing get_source/get_fullTarget refs");
            return 0;
        }

        VariableDefinition vElement = m.Body.Variables.FirstOrDefault(
            v => v.VariableType.FullName == "Rewired.IControllerTemplateElement");
        VariableDefinition vAxisSource = m.Body.Variables.FirstOrDefault(
            v => v.VariableType.FullName == "Rewired.IControllerTemplateAxisSource");
        if (vElement == null || vAxisSource == null)
        {
            errors.Add(Tag + ": PauseMenuShowControls::GetActionForButton missing template element/axis locals");
            return 0;
        }

        Repairs.Cleanup.LongBranches(m.Body);
        var insns = m.Body.Instructions;

        // Strip leading __Rewind::Note.
        if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
        {
            var noteMr = insns[1].Operand as MethodReference;
            if (noteMr != null && noteMr.DeclaringType.FullName == "__Rewind" && noteMr.Name == "Note")
            {
                insns[0].OpCode = OpCodes.Nop; insns[0].Operand = null;
                insns[1].OpCode = OpCodes.Nop; insns[1].Operand = null;
            }
        }

        int fixedGaps = 0;
        for (int i = 0; i < insns.Count; i++)
        {
            if (insns[i].OpCode != OpCodes.Ldstr || !string.Equals(insns[i].Operand as string, "__InterfaceInvoker()"))
                continue;
            if (i + 5 >= insns.Count) continue;

            var opaqueMr = insns[i + 1].Operand as MethodReference;
            if (opaqueMr == null || opaqueMr.DeclaringType.FullName != "__Rewind" || opaqueMr.Name != "Opaque")
                continue;

            // Gap 1 (button source):
            //   ldstr "__InterfaceInvoker()"; call __Rewind::Opaque; stloc V_13;
            //   ldloc V_13; call __Rewind::Reference<object>; isinst IControllerTemplateButtonSource
            // -> ldloc vElement; callvirt IControllerTemplateElement::get_source()
            if (insns[i + 5].OpCode == OpCodes.Isinst &&
                insns[i + 5].Operand is TypeReference &&
                ((TypeReference)insns[i + 5].Operand).FullName == "Rewired.IControllerTemplateButtonSource")
            {
                insns[i].OpCode = OpCodes.Ldloc; insns[i].Operand = vElement;
                insns[i + 1].OpCode = OpCodes.Callvirt; insns[i + 1].Operand = getSource;
                insns[i + 2].OpCode = OpCodes.Nop; insns[i + 2].Operand = null;
                insns[i + 3].OpCode = OpCodes.Nop; insns[i + 3].Operand = null;
                insns[i + 4].OpCode = OpCodes.Nop; insns[i + 4].Operand = null;
                fixedGaps++;
                continue;
            }

            // Gap 2 (axis fullTarget fallback for ControllerElementTarget::.ctor):
            //   ldstr "__InterfaceInvoker()"; call __Rewind::Opaque; stloc V_19;
            //   ldloca V_4; ldloc V_19; call __Rewind::Reference<IControllerElementTarget>; call .ctor
            // -> nop; nop; nop; [ldloca V_4]; ldloc vAxisSource; callvirt IControllerTemplateAxisSource::get_fullTarget()
            if (i + 6 < insns.Count &&
                insns[i + 6].OpCode == OpCodes.Call &&
                insns[i + 6].Operand is MethodReference &&
                ((MethodReference)insns[i + 6].Operand).FullName ==
                "System.Void Rewired.ControllerElementTarget::.ctor(Rewired.IControllerElementTarget)")
            {
                insns[i].OpCode = OpCodes.Nop; insns[i].Operand = null;
                insns[i + 1].OpCode = OpCodes.Nop; insns[i + 1].Operand = null;
                insns[i + 2].OpCode = OpCodes.Nop; insns[i + 2].Operand = null;
                // insns[i + 3] is ldloca V_4 (preserved)
                insns[i + 4].OpCode = OpCodes.Ldloc; insns[i + 4].Operand = vAxisSource;
                insns[i + 5].OpCode = OpCodes.Callvirt; insns[i + 5].Operand = getFullTarget;
                fixedGaps++;
            }
        }

        if (fixedGaps != 2)
        {
            errors.Add(Tag + ": expected 2 __InterfaceInvoker gaps in PauseMenuShowControls::GetActionForButton, fixed " + fixedGaps);
            return 0;
        }

        foreach (Instruction ins in insns)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "__Rewind")
            {
                errors.Add(Tag + ": remaining __Rewind call in PauseMenuShowControls::GetActionForButton: " + mr.FullName);
                return 0;
            }
        }

        changed.Add(m);
        log.Add(Tag + " repaired PauseMenuShowControls::GetActionForButton(int) (2 InterfaceInvoker gaps)");
        return 1;
    }

    // Rewind confused three identical empty methods. A virtual DeactivateModule
    // here dispatches to ClearSelection before OnEnable even sets m_EventSystem.
    static int RepairInputLifecycle(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        const string owner = "UnityEngine.EventSystems.BaseInputModule";
        var type = module.GetType(owner);
        var parent = module.GetType("UnityEngine.EventSystems.UIBehaviour");
        if (type == null || parent == null || type.BaseType.FullName != parent.FullName)
        {
            errors.Add(Tag + ": expected BaseInputModule : UIBehaviour");
            return 0;
        }
        int count = 0;
        foreach (string name in new[] { "OnEnable", "OnDisable" })
        {
            var method = FindBody(type, name, owner, errors);
            var target = FindBody(parent, name, parent.FullName, errors);
            if (method == null || target == null) continue;
            var call = UniqueOrNull(method.Body.Instructions, i => i.OpCode == OpCodes.Callvirt &&
                ((MethodReference)i.Operand).FullName == "System.Void " + owner + "::DeactivateModule()");
            var refresh = UniqueOrNull(method.Body.Instructions, i => i.OpCode == OpCodes.Callvirt &&
                ((MethodReference)i.Operand).FullName == "System.Void UnityEngine.EventSystems.EventSystem::UpdateModules()");
            if (call == null || refresh == null || call.Previous == null || call.Previous.OpCode != OpCodes.Ldarg_0 ||
                (call.Offset < refresh.Offset) != (name == "OnEnable") || target.IsStatic ||
                target.HasParameters || target.ReturnType.MetadataType != MetadataType.Void)
            {
                errors.Add(Tag + ": unexpected lifecycle calls in " + method.FullName);
                continue;
            }
            call.OpCode = OpCodes.Call;
            call.Operand = target;
            changed.Add(method);
            log.Add(Tag + " repaired " + owner + "::" + name + " base call");
            count++;
        }
        return count;
    }

    // The two lost flag tests in the bytes-only path each select equivalent
    // copies of the same arguments. Keep the direct path for other formats.
    // The recovered binary reader itself also contains native gaps, so route
    // only the game's known binary payloads through typed readers, then resume
    // at ApplyPrefabModifications. The caller still runs OnAfterDeserialize.
    internal static int RepairOdinBinary(ModuleDefinition module, ISet<MethodDefinition> changed,
                                          List<string> log, List<string> errors)
    {
        const string owner = "Sirenix.Serialization.UnitySerializationUtility";
        const string data = "Sirenix.Serialization.SerializationData";
        const string objects = "System.Collections.Generic.List`1<UnityEngine.Object>";
        var type = module.GetType(owner);
        var record = module.GetType(data);
        var method = type == null ? null : UniqueOrNull(type.Methods, m => m.HasBody && m.IsStatic &&
            m.FullName == "System.Void " + owner + "::DeserializeUnityObject(UnityEngine.Object," + data +
            "&,Sirenix.Serialization.DeserializationContext,System.Boolean," + objects + ")");
        if (method == null || record == null)
        {
            errors.Add(Tag + ": missing Odin SerializationData deserializer");
            return 0;
        }
        var bytes = UniqueOrNull(record.Fields, f => f.Name == "SerializedBytes" && f.FieldType.FullName == "System.Byte[]");
        var refs = UniqueOrNull(record.Fields, f => f.Name == "ReferencedUnityObjects" && f.FieldType.FullName == objects);
        var code = method.Body.Instructions;
        var flags = code.Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "__undefined()").ToArray();
        var format = code.FirstOrDefault(i => i.OpCode == OpCodes.Ldfld &&
            ((FieldReference)i.Operand).FullName == "Sirenix.Serialization.DataFormat " + data + "::SerializedFormat");
        // The prefab fallback also calls this overload, but only the primary
        // bytes path proceeds directly to the prefab modification call.
        var decode = UniqueOrNull(code, i => i.OpCode == OpCodes.Call && ((MethodReference)i.Operand).FullName ==
            "System.Void " + owner + "::DeserializeUnityObject(UnityEngine.Object,System.Byte[]&," + objects +
            "&,Sirenix.Serialization.DataFormat,Sirenix.Serialization.DeserializationContext)" &&
            code.Skip(code.IndexOf(i) + 1).Take(6).Any(next => next.OpCode == OpCodes.Call &&
                ((MethodReference)next.Operand).Name == "ApplyPrefabModifications"));
        if (bytes == null || refs == null || format == null || format.Previous.OpCode != OpCodes.Ldarg_1 ||
            decode == null || decode.Next.OpCode != OpCodes.Ldarg_0 || flags.Length != 2 ||
            flags.Any(i => i.Next.OpCode != OpCodes.Call ||
                ((MethodReference)i.Next.Operand).FullName != "T __Rewind::Opaque<System.Byte>(System.String)" ||
                i.Next.Next.OpCode != OpCodes.Ldc_I4_4 || i.Next.Next.Next.OpCode != OpCodes.And) ||
            format.Offset >= flags[0].Offset || flags[1].Offset >= decode.Offset)
        {
            errors.Add(Tag + ": unexpected Odin binary dispatch or prefab continuation in " + method.FullName);
            return 0;
        }
        foreach (var flag in flags)
        {
            flag.OpCode = OpCodes.Ldc_I4_0;
            flag.Operand = null;
            flag.Next.OpCode = OpCodes.Nop;
            flag.Next.Operand = null;
        }
        var read = new MethodReference("TryRead", module.TypeSystem.Boolean, VitaOpt.MakeCompatTypeRef(module, "PuzzleReader"));
        read.Parameters.Add(new ParameterDefinition(method.Parameters[0].ParameterType));
        read.Parameters.Add(new ParameterDefinition(bytes.FieldType));
        read.Parameters.Add(new ParameterDefinition(refs.FieldType));
        Repairs.Cleanup.LongBranches(method.Body);
        var il = method.Body.GetILProcessor();
        var start = format.Previous;
        il.InsertBefore(start, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(start, il.Create(OpCodes.Ldfld, (FieldReference)format.Operand));
        il.InsertBefore(start, il.Create(OpCodes.Brtrue, start)); // DataFormat.Binary == 0
        il.InsertBefore(start, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(start, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(start, il.Create(OpCodes.Ldfld, bytes));
        il.InsertBefore(start, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(start, il.Create(OpCodes.Ldfld, refs));
        il.InsertBefore(start, il.Create(OpCodes.Call, read));
        il.InsertBefore(start, il.Create(OpCodes.Brtrue, decode.Next));
        changed.Add(method);
        log.Add(Tag + " repaired " + owner + "::DeserializeUnityObject binary dispatch");
        return 1;
    }

    const MethodAttributes InterfaceMethod = MethodAttributes.Public | MethodAttributes.Final |
        MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot;

    // Keep the type bindings in the game assembly. The compat assembly has no
    // game references, and the runtime needs neither reflection nor type lookup
    // from an Odin type name. Field order follows the pinned binary records.
    static int RepairPuzzleReaders(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        var schemas = new Dictionary<string, string[]> {
            { "LAB_PatternLock", new[] { "Buttons", "Lights", "states", "solution" } },
            { "LAB_PatternPond", new[] { "one", "two", "three", "four", "five", "six" } },
            { "LAB_Waage", new[] { "sets" } },
            { "LAB_Waage/WeightSet", new[] { "item", "weight", "pickup", "tiny" } },
            { "ROT_Mural", new[] { "moons" } },
            { "ROT_Mural/Moon", new[] { "Name", "Pos", "DesiredPos", "State", "Rot", "moon", "tiny", "Ring" } }
        };
        var reader = VitaOpt.MakeCompatTypeRef(module, "PuzzleReader");
        var contract = VitaOpt.MakeCompatTypeRef(module, "IPuzzleData");
        var unityObject = module.GetTypeReferences().FirstOrDefault(t => t.FullName == "UnityEngine.Object");
        int count = 0;
        foreach (var schema in schemas)
        {
            var type = module.GetType(schema.Key);
            bool nested = schema.Key.Contains("/");
            if (type == null || unityObject == null || type.Methods.Any(m => m.Name == "ReadPuzzle") ||
                (nested ? !type.Methods.Any(m => m.IsConstructor && m.IsPublic && !m.IsStatic && !m.HasParameters) :
                 type.BaseType.FullName != "Sirenix.OdinInspector.SerializedMonoBehaviour"))
            {
                errors.Add(Tag + ": unexpected Odin record " + schema.Key);
                continue;
            }
            var method = new MethodDefinition("ReadPuzzle", InterfaceMethod, module.TypeSystem.Void);
            method.Parameters.Add(new ParameterDefinition(reader));
            var il = method.Body.GetILProcessor();
            foreach (string name in schema.Value)
            {
                var field = UniqueOrNull(type.Fields, f => f.Name == name && !f.IsStatic);
                var ft = field == null ? null : field.FieldType;
                string getter = null;
                bool reference = false;
                TypeReference element = null;
                switch (ft == null ? "" : ft.FullName)
                {
                    case "System.Boolean[,]": getter = "ReadBits"; break;
                    case "UnityEngine.GameObject[,]": getter = "ReadLights"; break;
                    case "UnityEngine.MeshRenderer[,]": getter = "ReadButtons"; break;
                    case "System.String": getter = "ReadText"; break;
                    case "System.Int32": getter = "ReadInt"; break;
                    case "System.Single": getter = "ReadFloat"; break;
                    case "UnityEngine.Transform": case "UnityEngine.GameObject": case "AnItem":
                        getter = "ReadReference"; reference = true; break;
                    case "ROT_Mural/Moon[]":
                        getter = "ReadArray"; element = ((ArrayType)ft).ElementType; break;
                    case "System.Collections.Generic.List`1<LAB_Waage/WeightSet>":
                        getter = "ReadList"; element = ((GenericInstanceType)ft).GenericArguments[0]; break;
                    default:
                        errors.Add(Tag + ": missing or unsupported Odin field " + schema.Key + "." + name);
                        continue;
                }
                var read = new MethodReference(getter, reference ? unityObject : ft, reader) { HasThis = true };
                read.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
                MethodReference call = read;
                if (element != null)
                {
                    var record = module.GetType(element.FullName);
                    var ctor = record == null ? null : UniqueOrNull(record.Methods, m =>
                        m.IsConstructor && m.IsPublic && !m.IsStatic && !m.HasParameters);
                    if (ctor == null || type.Methods.Any(m => m.Name == "NewPuzzleItem"))
                    {
                        errors.Add(Tag + ": unexpected puzzle collection constructor for " + field.FullName);
                        continue;
                    }
                    var factory = new MethodDefinition("NewPuzzleItem", InterfaceMethod, contract);
                    var create = factory.Body.GetILProcessor();
                    create.Emit(OpCodes.Newobj, ctor);
                    create.Emit(OpCodes.Ret);
                    type.Interfaces.Add(new InterfaceImplementation(VitaOpt.MakeCompatTypeRef(module, "IPuzzleFactory")));
                    type.Methods.Add(factory);
                    changed.Add(factory);
                    count++;

                    var item = new GenericParameter("T", read);
                    read.GenericParameters.Add(item);
                    if (ft.IsArray) read.ReturnType = new ArrayType(item);
                    else
                    {
                        var list = new GenericInstanceType(((GenericInstanceType)ft).ElementType);
                        list.GenericArguments.Add(item);
                        read.ReturnType = list;
                    }
                    var specialized = new GenericInstanceMethod(read);
                    specialized.GenericArguments.Add(element);
                    call = specialized;
                }
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, name);
                il.Emit(OpCodes.Callvirt, call);
                if (reference) il.Emit(OpCodes.Castclass, ft);
                il.Emit(OpCodes.Stfld, field);
            }
            il.Emit(OpCodes.Ret);
            type.Interfaces.Add(new InterfaceImplementation(contract));
            type.Methods.Add(method);
            changed.Add(method);
            log.Add(Tag + " added typed Odin reader for " + schema.Key);
            count++;
        }
        return count;
    }

    // IL2CPP inlined the rank-two array operations in the delayed press.
    // Keep the original button decoding, yields, SFX and solved callback.
    static int RepairPatternLock(ModuleDefinition module, ISet<MethodDefinition> changed,
                                 List<string> log, List<string> errors)
    {
        const string owner = "LAB_PatternLock";
        var type = module.GetType(owner);
        var delayed = module.GetType(owner + "/<delayed>d__16");
        var check = FindBody(type, "checkSolution", owner, errors);
        var set = FindBody(type, "setButtonState", owner, errors);
        var move = FindBody(delayed, "MoveNext", owner + ".delayed", errors);
        if (set == null || move == null || check == null) return 0;

        var states = type.Fields.FirstOrDefault(f => f.Name == "states");
        var solution = type.Fields.FirstOrDefault(f => f.Name == "solution");
        var busy = type.Fields.FirstOrDefault(f => f.Name == "busy");
        var buttons = type.Fields.FirstOrDefault(f => f.Name == "Buttons");
        var lights = type.Fields.FirstOrDefault(f => f.Name == "Lights");
        var on = type.Fields.FirstOrDefault(f => f.Name == "On");
        var off = type.Fields.FirstOrDefault(f => f.Name == "Off");
        var column = delayed.Fields.FirstOrDefault(f => f.Name == "<column>5__3");
        var row = delayed.Fields.FirstOrDefault(f => f.Name == "<row>5__2");
        var material = FindCall(set, "System.Void UnityEngine.Renderer::set_material(UnityEngine.Material)");
        var active = FindCall(set, "System.Void UnityEngine.GameObject::SetActive(System.Boolean)");
        var code = move.Body.Instructions;
        var uses = code.Where(i => i.OpCode == OpCodes.Ldfld && i.Operand == busy).ToArray();
        var effects = code.Where(i => Convert.ToString(i.Operand) == "System.Void __Rewind::Effect(System.String)").ToArray();
        var click = UniqueOrNull(code, i => Convert.ToString(i.Operand) ==
            "System.Void FMODUnity.RuntimeManager::PlayOneShot(System.String,UnityEngine.Vector3)");
        var lit = UniqueOrNull(code, i => active != null && Convert.ToString(i.Operand) == active.FullName);
        var branch = uses.Length == 2 ? code.SkipWhile(i => i != uses[1]).FirstOrDefault(i =>
            i.OpCode == OpCodes.Brtrue || i.OpCode == OpCodes.Brtrue_S) : null;
        var reads = check.Body.Instructions.Where(IsFrameCall).ToArray();
        if (new[] { states, solution, busy, buttons, lights, on, off, column, row }.Any(f => f == null) ||
            material == null || active == null || set.Parameters.Count != 3 || uses.Length != 2 ||
            effects.Length != 3 || click == null || lit == null || reads.Length != 2 ||
            !(uses[0].Offset < effects[0].Offset && effects[0].Offset < click.Offset &&
              click.Offset < effects[1].Offset && effects[1].Offset < lit.Offset &&
              lit.Offset < uses[1].Offset && branch != null && branch.Offset < effects[2].Offset) ||
            effects[2].Previous.OpCode != OpCodes.Ldstr ||
            move.Body.Variables.Count <= 4 || move.Body.Variables[4].VariableType.FullName != owner ||
            check.Body.Variables.Count <= 4 || check.Body.Variables[1].VariableType.FullName != "System.Int32" ||
            check.Body.Variables[4].VariableType.FullName != "System.Int32")
        {
            errors.Add(Tag + ": unexpected pattern lock grid or coroutine");
            return 0;
        }

        var get = GridAccess(module, states, false);
        var put = GridAccess(module, states, true);
        set.Body = new MethodBody(set);
        var il = set.Body.GetILProcessor();
        Action<FieldDefinition> cell = field =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
        };
        cell(states);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, put);
        var useOff = il.Create(OpCodes.Ldarg_0);
        var chosen = new VariableDefinition(on.FieldType);
        set.Body.Variables.Add(chosen);
        var apply = il.Create(OpCodes.Stloc, chosen);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, useOff);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, on);
        il.Emit(OpCodes.Br, apply);
        il.Append(useOff);
        il.Emit(OpCodes.Ldfld, off);
        il.Append(apply);
        cell(buttons);
        il.Emit(OpCodes.Call, GridAccess(module, buttons, false));
        il.Emit(OpCodes.Ldloc, chosen);
        il.Emit(OpCodes.Callvirt, material);
        cell(lights);
        il.Emit(OpCodes.Call, GridAccess(module, lights, false));
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Callvirt, active);
        il.Emit(OpCodes.Ret);

        // Replace just the two missing reads in the original comparison loop.
        Repairs.Cleanup.LongBranches(check.Body);
        ClearRewindNote(check.Body);
        il = check.Body.GetILProcessor();
        foreach (var read in reads)
        {
            var field = read == reads[0] ? states : solution;
            read.Previous.OpCode = OpCodes.Ldarg_0;
            read.Previous.Operand = null;
            il.InsertBefore(read, il.Create(OpCodes.Ldfld, field));
            il.InsertBefore(read, il.Create(OpCodes.Ldloc_1));
            il.InsertBefore(read, il.Create(OpCodes.Ldloc, check.Body.Variables[4]));
            il.InsertBefore(read, il.Create(OpCodes.Call, get));
            read.OpCode = OpCodes.Conv_I8;
            read.Operand = null;
        }

        // All four grids are indexed [column, row], including busy. Keep the
        // original early return for a second press while that button is busy.
        Repairs.Cleanup.LongBranches(move.Body);
        ClearRewindNote(move.Body);
        il = move.Body.GetILProcessor();
        var self = move.Body.Variables[4];
        Action<Instruction> indices = end =>
        {
            il.InsertBefore(end, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(end, il.Create(OpCodes.Ldfld, column));
            il.InsertBefore(end, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(end, il.Create(OpCodes.Ldfld, row));
        };
        Action<Instruction, Instruction> clear = (start, end) =>
            ClearInstructions(move.Body, code.IndexOf(start), code.IndexOf(end) - code.IndexOf(start));
        clear(uses[1].Next, branch);
        indices(branch);
        il.InsertBefore(branch, il.Create(OpCodes.Call, get));
        clear(effects[2].Previous, effects[2].Next);
        var mark = effects[2].Next;
        il.InsertBefore(mark, il.Create(OpCodes.Ldloc, self));
        il.InsertBefore(mark, il.Create(OpCodes.Ldfld, busy));
        indices(mark);
        il.InsertBefore(mark, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(mark, il.Create(OpCodes.Call, put));

        var toggle = lit.Next;
        clear(click.Next, toggle);
        il.InsertBefore(toggle, il.Create(OpCodes.Ldloc, self));
        indices(toggle);
        il.InsertBefore(toggle, il.Create(OpCodes.Ldloc, self));
        il.InsertBefore(toggle, il.Create(OpCodes.Ldfld, states));
        indices(toggle);
        il.InsertBefore(toggle, il.Create(OpCodes.Call, get));
        il.InsertBefore(toggle, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(toggle, il.Create(OpCodes.Ceq));
        il.InsertBefore(toggle, il.Create(OpCodes.Callvirt, set));

        var release = effects[0].Next;
        clear(uses[0].Next, release);
        indices(release);
        il.InsertBefore(release, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(release, il.Create(OpCodes.Call, put));
        changed.UnionWith(new[] { move, set, check });
        log.Add(Tag + " restored pattern lock press, display and solution reads");
        return 3;
    }

    static MethodReference GridAccess(ModuleDefinition module, FieldDefinition field, bool write)
    {
        var array = (ArrayType)field.FieldType;
        var method = new MethodReference(write ? "Set" : "Get",
            write ? module.TypeSystem.Void : array.ElementType, array) { HasThis = true };
        method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        if (write) method.Parameters.Add(new ParameterDefinition(array.ElementType));
        return method;
    }

    // Retain emission, distance/angle thresholds, camera throttling and expiry.
    // Rewind splits the vertex array pointer across floats immediately after
    // expiry, then loses Point reads and the mesh writes throughout the loop.
    static int RepairTimedTrail(ModuleDefinition module, ISet<MethodDefinition> changed,
                                List<string> log, List<string> errors)
    {
        const string owner = "TimedTrailRenderer";
        var type = module.GetType(owner);
        var point = module.GetType(owner + "/Point");
        var update = FindBody(type, "Update", owner, errors);
        if (update == null) return 0;
        var body = update.Body;
        var code = body.Instructions;
        var clear = UniqueOrNull(code, i => i.OpCode == OpCodes.Callvirt &&
            ((MethodReference)i.Operand).FullName == "System.Void System.Collections.ArrayList::Clear()");
        var submit = UniqueOrNull(code, i => i.OpCode == OpCodes.Callvirt &&
            ((MethodReference)i.Operand).FullName == "System.Void UnityEngine.Mesh::set_triangles(System.Int32[])");
        if (clear == null || submit == null || clear.Offset >= submit.Offset || submit.Next == null ||
            submit.Next.Next == null || submit.Next.Next.OpCode != OpCodes.Ret || body.ExceptionHandlers.Count != 3 ||
            code[0].OpCode != OpCodes.Ldstr || code[1].OpCode != OpCodes.Call ||
            ((MethodReference)code[1].Operand).FullName != "System.Void __Rewind::Note(System.String)")
        {
            errors.Add(Tag + ": unexpected TimedTrailRenderer.Update mesh boundaries");
            return 0;
        }
        var tail = new HashSet<Instruction>(code.Skip(code.IndexOf(clear) + 1).Take(code.IndexOf(submit) - code.IndexOf(clear)));
        var loop = UniqueOrNull(body.ExceptionHandlers, h => h.HandlerType == ExceptionHandlerType.Finally &&
            tail.Contains(h.TryStart) && tail.Contains(h.HandlerEnd));
        var gaps = code.Where(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).DeclaringType.Name == "__Rewind").Skip(1).ToArray();
        if (loop == null || gaps.Any(i => !tail.Contains(i)) ||
            gaps.Count(i => ((MethodReference)i.Operand).Name == "Opaque") != 30 ||
            gaps.Count(i => ((MethodReference)i.Operand).Name == "Effect") != 14 ||
            code.Any(i => !tail.Contains(i) && tail.Contains(i.Operand as Instruction)))
        {
            errors.Add(Tag + ": unexpected TimedTrailRenderer.Update mesh loop, branches or Rewind gaps");
            return 0;
        }
        var args = new[] { "o", "Cameramain", "points", "lifeTime", "colors", "sizes", "uvLengthScale", "higherQualityUVs" }
            .Select(name => UniqueOrNull(type.Fields, f => !f.IsStatic && f.Name == name)).ToArray();
        var fields = new[] { "position", "timeCreated", "lineBreak" }
            .Select(name => point == null ? null : UniqueOrNull(point.Fields, f => !f.IsStatic && f.Name == name)).ToArray();
        if (args.Any(f => f == null) || fields.Any(f => f == null) ||
            !args.Select(f => f.FieldType.FullName).SequenceEqual(new[] { "UnityEngine.GameObject", "UnityEngine.Camera",
                "System.Collections.ArrayList", "System.Single", "UnityEngine.Color[]", "System.Single[]",
                "System.Single", "System.Boolean" }) ||
            !fields.Select(f => f.FieldType.FullName).SequenceEqual(new[] { "UnityEngine.Vector3", "System.Single", "System.Boolean" }))
        {
            errors.Add(Tag + ": unexpected TimedTrailRenderer or Point fields");
            return 0;
        }
        var sample = VitaOpt.MakeCompatTypeRef(module, "TrailSample");
        sample.IsValueType = true;
        var ctor = new MethodReference(".ctor", module.TypeSystem.Void, sample) { HasThis = true };
        var get = new MethodDefinition("GetTrailSample", InterfaceMethod, sample);
        var read = get.Body.GetILProcessor();
        foreach (var field in fields)
        {
            ctor.Parameters.Add(new ParameterDefinition(field.FieldType));
            read.Emit(OpCodes.Ldarg_0);
            read.Emit(OpCodes.Ldfld, field);
        }
        read.Emit(OpCodes.Newobj, ctor);
        read.Emit(OpCodes.Ret);
        point.Interfaces.Add(new InterfaceImplementation(VitaOpt.MakeCompatTypeRef(module, "ITrailPoint")));
        point.Methods.Add(get);
        changed.Add(get);

        Repairs.Cleanup.LongBranches(body);
        body.ExceptionHandlers.Remove(loop);
        var il = body.GetILProcessor();
        var done = submit.Next;
        while (clear.Next != done) il.Remove(clear.Next);
        il.Remove(code[1]);
        il.Remove(code[0]);
        var build = new MethodReference("Rebuild", module.TypeSystem.Void, sample);
        foreach (var arg in args)
        {
            build.Parameters.Add(new ParameterDefinition(arg.FieldType));
            il.InsertBefore(done, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(done, il.Create(OpCodes.Ldfld, arg));
        }
        il.InsertBefore(done, il.Create(OpCodes.Call, build));
        changed.Add(update);
        log.Add(Tag + " repaired TimedTrailRenderer::Update mesh rebuild and Point access");
        return 2;
    }

    static int RepairPatternCtors(ModuleDefinition module, ISet<MethodDefinition> changed,
                                  List<string> log, List<string> errors)
    {
        int total = 0;
        string[] typeNames = { "LAB_PatternLock", "LAB_PatternPond" };
        foreach (string tname in typeNames)
        {
            TypeDefinition td = module.GetType(tname);
            if (td == null) continue;
            MethodDefinition ctor = td.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0 && m.HasBody);
            if (ctor == null) continue;

            ILProcessor il = ctor.Body.GetILProcessor();
            var insns = ctor.Body.Instructions;
            int patched = 0;
            for (int i = 0; i < insns.Count; i++)
            {
                if (insns[i].OpCode != OpCodes.Stfld) continue;
                var fr = insns[i].Operand as FieldReference;
                var arrType = fr != null ? fr.FieldType as ArrayType : null;
                if (arrType == null || arrType.Rank != 2) continue;

                // Match Rewind pattern: ldstr; call __Rewind::Opaque; stloc V; ldarg.0; ldloc V; call __Rewind::Reference; stfld
                if (i < 6) continue;
                var mrRef = insns[i - 1].Operand as MethodReference;
                var mrOpq = insns[i - 5].Operand as MethodReference;
                if (mrRef == null || mrOpq == null) continue;
                if (mrRef.DeclaringType.Name != "__Rewind" || mrOpq.DeclaringType.Name != "__Rewind") continue;

                var arrCtor = new MethodReference(".ctor", module.TypeSystem.Void, arrType) { HasThis = true };
                arrCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                arrCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                Instruction anchor = insns[i];
                for (int k = 1; k <= 6; k++)
                    il.Remove(insns[i - k]);
                i -= 6;

                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldc_I4_3));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldc_I4_3));
                il.InsertBefore(anchor, il.Create(OpCodes.Newobj, arrCtor));
                i += 4;
                patched++;
            }

            if (patched > 0)
            {
                // Drop leading __Rewind::Note if present
                if (insns.Count >= 2 && insns[0].OpCode == OpCodes.Ldstr)
                {
                    var mrNote = insns[1].Operand as MethodReference;
                    if (mrNote != null && mrNote.DeclaringType.Name == "__Rewind")
                    {
                        il.Remove(insns[1]);
                        il.Remove(insns[0]);
                    }
                }
                changed.Add(ctor);
                log.Add(Tag + " repaired " + tname + "::.ctor() (" + patched + "x 3x3 arrays)");
                total++;
            }
        }
        return total;
    }

    static int RepairPathReturnQueue(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("Pathfinding.PathReturnQueue");
        if (td == null) { errors.Add(Tag + ": no type Pathfinding.PathReturnQueue"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "ReturnPaths" && x.Parameters.Count == 1 && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no Pathfinding.PathReturnQueue::ReturnPaths(bool)"); return 0; }

        FieldDefinition fQueue = td.Fields.FirstOrDefault(f => f.Name == "pathReturnQueue");
        FieldDefinition fClaimed = td.Fields.FirstOrDefault(f => f.Name == "pathsClaimedSilentlyBy");
        MethodReference dtUtcNow = null, dtTicks = null, monEnter = null, monExit = null;
        MethodReference qCount = null, qDequeue = null, iReturnPath = null, iAdvanceState = null, pRelease = null;

        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr == null) continue;
            string fn = mr.FullName;
            if (fn.Contains("DateTime::get_UtcNow()")) dtUtcNow = mr;
            else if (fn.Contains("DateTime::get_Ticks()")) dtTicks = mr;
            else if (fn.Contains("Monitor::Enter(System.Object,System.Boolean&)")) monEnter = mr;
            else if (fn.Contains("Monitor::Exit(System.Object)")) monExit = mr;
            else if (mr.Name == "get_Count" && mr.DeclaringType.Name.StartsWith("Queue`1")) qCount = mr;
            else if (mr.Name == "Dequeue" && mr.DeclaringType.Name.StartsWith("Queue`1")) qDequeue = mr;
            else if (mr.Name == "ReturnPath" && mr.DeclaringType.Name == "IPathInternals") iReturnPath = mr;
            else if (mr.Name == "AdvanceState" && mr.DeclaringType.Name == "IPathInternals") iAdvanceState = mr;
            else if (mr.Name == "Release" && mr.DeclaringType.Name == "Path") pRelease = mr;
        }

        if (fQueue == null || fClaimed == null || dtUtcNow == null || dtTicks == null ||
            monEnter == null || monExit == null || qCount == null || qDequeue == null ||
            iReturnPath == null || iAdvanceState == null || pRelease == null)
        {
            errors.Add(Tag + ": Pathfinding.PathReturnQueue::ReturnPaths missing expected member refs");
            return 0;
        }

        TypeReference pathType = (fQueue.FieldType as GenericInstanceType).GenericArguments[0];
        m.Body = new MethodBody(m) { InitLocals = true };
        var vTargetTick = new VariableDefinition(module.TypeSystem.Int64);
        var vCounter = new VariableDefinition(module.TypeSystem.Int32);
        var vDt = new VariableDefinition(dtUtcNow.ReturnType);
        var vTaken = new VariableDefinition(module.TypeSystem.Boolean);
        var vPath = new VariableDefinition(pathType);
        m.Body.Variables.Add(vTargetTick);
        m.Body.Variables.Add(vCounter);
        m.Body.Variables.Add(vDt);
        m.Body.Variables.Add(vTaken);
        m.Body.Variables.Add(vPath);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction setZero = il.Create(OpCodes.Ldc_I4_0);
        Instruction loopStart = il.Create(OpCodes.Ldc_I4_0);
        Instruction dequeuePath = il.Create(OpCodes.Ldarg_0);
        Instruction afterExitEmpty = il.Create(OpCodes.Ret);
        Instruction afterExitDeq = il.Create(OpCodes.Ldloc, vPath);
        Instruction retEnd = il.Create(OpCodes.Ret);

        // targetTick = timeSlice ? DateTime.UtcNow.Ticks + 10000L : 0L;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, setZero);
        il.Emit(OpCodes.Call, dtUtcNow);
        il.Emit(OpCodes.Stloc, vDt);
        il.Emit(OpCodes.Ldloca, vDt);
        il.Emit(OpCodes.Call, dtTicks);
        il.Emit(OpCodes.Ldc_I8, 10000L);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vTargetTick);
        il.Emit(OpCodes.Br, loopStart);

        il.Append(setZero);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stloc, vTargetTick);

        // while (true)
        il.Append(loopStart);
        il.Emit(OpCodes.Stloc, vTaken);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fQueue);
        il.Emit(OpCodes.Ldloca, vTaken);
        il.Emit(OpCodes.Call, monEnter);

        // if (pathReturnQueue.Count == 0) { if (taken) Monitor.Exit(q); return; }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fQueue);
        il.Emit(OpCodes.Callvirt, qCount);
        il.Emit(OpCodes.Brtrue, dequeuePath);

        il.Emit(OpCodes.Ldloc, vTaken);
        il.Emit(OpCodes.Brfalse, afterExitEmpty);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fQueue);
        il.Emit(OpCodes.Call, monExit);
        il.Append(afterExitEmpty);

        // path = pathReturnQueue.Dequeue(); if (taken) Monitor.Exit(q);
        il.Append(dequeuePath);
        il.Emit(OpCodes.Ldfld, fQueue);
        il.Emit(OpCodes.Callvirt, qDequeue);
        il.Emit(OpCodes.Stloc, vPath);

        il.Emit(OpCodes.Ldloc, vTaken);
        il.Emit(OpCodes.Brfalse, afterExitDeq);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fQueue);
        il.Emit(OpCodes.Call, monExit);

        // ((IPathInternals)path).ReturnPath();
        // ((IPathInternals)path).AdvanceState(PathState.Returned /*4*/);
        // path.Release(pathsClaimedSilentlyBy, true);
        il.Append(afterExitDeq);
        il.Emit(OpCodes.Callvirt, iReturnPath);
        il.Emit(OpCodes.Ldloc, vPath);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Callvirt, iAdvanceState);
        il.Emit(OpCodes.Ldloc, vPath);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fClaimed);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, pRelease);

        // if (++counter > 5 && timeSlice) { counter = 0; if (DateTime.UtcNow.Ticks >= targetTick) return; }
        il.Emit(OpCodes.Ldloc, vCounter);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, vCounter);
        il.Emit(OpCodes.Ldc_I4_5);
        il.Emit(OpCodes.Ble, loopStart);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, loopStart);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vCounter);
        il.Emit(OpCodes.Call, dtUtcNow);
        il.Emit(OpCodes.Stloc, vDt);
        il.Emit(OpCodes.Ldloca, vDt);
        il.Emit(OpCodes.Call, dtTicks);
        il.Emit(OpCodes.Ldloc, vTargetTick);
        il.Emit(OpCodes.Blt, loopStart);
        il.Append(retEnd);

        changed.Add(m);
        log.Add(Tag + " repaired Pathfinding.PathReturnQueue::ReturnPaths(bool)");
        return 1;
    }

    // The native constructor clears two adjacent one-byte comparers in one store.
    // Both are empty structs, already zeroed by newobj. Rewind's marker throws
    // during EasyDecalManager initialization on the first camera callback.
    static int RepairDecalSetConstructor(ModuleDefinition module, ISet<MethodDefinition> changed,
                                         List<string> log, List<string> errors)
    {
        var type = module.GetType("ch.sycoforge.Decal.DecalSet");
        var ctor = FindBody(type, ".ctor", "DecalSet", errors);
        if (ctor == null) return 0;

        var fields = type.Fields.Where(f => !f.IsStatic).ToList();
        int ptc = fields.FindIndex(f => f.Name == "ptc");
        var projection = module.GetType("ch.sycoforge.Decal.ProjectionTechniqueComparer");
        var flags = module.GetType("ch.sycoforge.Decal.DeferredFlagsComparer");
        if (ptc < 0 || ptc + 1 >= fields.Count || fields[ptc + 1].Name != "dfc" ||
            projection == null || !projection.IsValueType || projection.HasFields ||
            flags == null || !flags.IsValueType || flags.HasFields ||
            fields[ptc].FieldType != projection || fields[ptc + 1].FieldType != flags)
        {
            errors.Add(Tag + ": expected adjacent empty ptc and dfc comparers in DecalSet");
            return 0;
        }

        var code = ctor.Body.Instructions;
        if (ctor.HasParameters || code.Count < 8 ||
            code[0].OpCode != OpCodes.Ldstr || code[1].OpCode != OpCodes.Call ||
            Convert.ToString(code[1].Operand) != "System.Void __Rewind::Note(System.String)" ||
            code[2].OpCode != OpCodes.Nop ||
            code[3].OpCode != OpCodes.Ldarg_0 || code[4].OpCode != OpCodes.Call ||
            Convert.ToString(code[4].Operand) != "System.Void System.Object::.ctor()" ||
            code[5].OpCode != OpCodes.Ldstr || (string)code[5].Operand != "__store2(&this.ptc, 0)" ||
            code[6].OpCode != OpCodes.Call || Convert.ToString(code[6].Operand) != "System.Void __Rewind::Effect(System.String)" ||
            code.Skip(7).Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).DeclaringType.FullName == "__Rewind"))
        {
            errors.Add(Tag + ": unexpected DecalSet constructor comparer initialization");
            return 0;
        }

        ClearInstructions(ctor.Body, 5, 2);
        ClearRewindNote(ctor.Body);
        changed.Add(ctor);
        log.Add(Tag + " removed redundant empty comparer store in DecalSet::.ctor()");
        return 1;
    }

    // Rewind split a List<T>.Enumerator into two Int64 locals and reconstructed
    // each RenderTargetIdentifier from just its first two fields. Keep selection,
    // sorting and the original try/finally, with typed values at both boundaries.
    static int RepairDecalRenderTargets(ModuleDefinition module, ISet<MethodDefinition> changed,
                                        List<string> log, List<string> errors)
    {
        var group = module.GetType("ch.sycoforge.Decal.DecalBufferGroup");
        var method = FindBody(group, "GetRenderTargets", "DecalBufferGroup", errors);
        if (method == null) return 0;
        const string builtin = "UnityEngine.Rendering.BuiltinRenderTextureType";
        const string target = "UnityEngine.Rendering.RenderTargetIdentifier";
        const string list = "System.Collections.Generic.List`1";
        var body = method.Body;
        var code = body.Instructions;
        var vars = body.Variables;
        var move = FindCall(method, "System.Boolean " + list + "/Enumerator<" + builtin + ">::MoveNext()");
        var iterator = move == null ? null : move.DeclaringType as GenericInstanceType;
        var get = UniqueOrNull(code, i => i.OpCode == OpCodes.Callvirt &&
            Convert.ToString(i.Operand) == list + "/Enumerator<!0> " + list + "<" + builtin + ">::GetEnumerator()");
        var convert = UniqueOrNull(code, i => i.OpCode == OpCodes.Call &&
            Convert.ToString(i.Operand) == target + " " + target + "::op_Implicit(" + builtin + ")");
        var add = UniqueOrNull(code, i => i.OpCode == OpCodes.Callvirt &&
            Convert.ToString(i.Operand) == "System.Void " + list + "<" + target + ">::Add(!0)");
        int enter = get == null ? -1 : code.IndexOf(get);
        int start = convert == null ? -1 : code.IndexOf(convert) - 2;
        int end = add == null ? -1 : code.IndexOf(add);
        if (get == null || convert == null || add == null || iterator == null ||
            iterator.ElementType.GenericParameters.Count != 1 || vars.Count < 17 ||
            vars[2].VariableType.MetadataType != MetadataType.Int64 ||
            vars[4].VariableType.FullName != list + "<" + target + ">" ||
            body.ExceptionHandlers.Count != 1 || body.ExceptionHandlers[0].HandlerType != ExceptionHandlerType.Finally ||
            start - enter != 15 || end - start != 18 ||
            code[enter + 3].OpCode != OpCodes.Stloc_2 || code[enter + 5].OpCode != OpCodes.Stloc_3 ||
            code[enter + 7].Operand != vars[2] || code[enter + 8].Operand != move ||
            convert.Previous.Previous.OpCode != OpCodes.Ldloc_3 || convert.Previous.OpCode != OpCodes.Conv_I4 ||
            add.Previous.Previous.Operand != vars[4] || add.Previous.Operand != vars[16])
        {
            errors.Add(Tag + ": unexpected DecalBufferGroup.GetRenderTargets enumerator or target copy");
            return 0;
        }

        // Transfer GetEnumerator directly into the local addressed by MoveNext and Dispose.
        vars[2].VariableType = iterator;
        ClearInstructions(body, enter + 1, 5);
        get.Next.OpCode = OpCodes.Stloc_2;

        var current = new MethodReference("get_Current", iterator.ElementType.GenericParameters[0], iterator)
            { HasThis = true };
        var implicitTarget = convert.Operand;
        ClearInstructions(body, start, end - start);
        code[start].OpCode = OpCodes.Ldloc;
        code[start].Operand = vars[4];
        code[start + 1].OpCode = OpCodes.Ldloca;
        code[start + 1].Operand = vars[2];
        code[start + 2].OpCode = OpCodes.Call;
        code[start + 2].Operand = current;
        code[start + 3].OpCode = OpCodes.Call;
        code[start + 3].Operand = implicitTarget;
        changed.Add(method);
        log.Add(Tag + " restored typed decal render target enumeration");
        return 1;
    }

    static int RepairDecalEnumHelper(ModuleDefinition module, ISet<MethodDefinition> changed,
                                     List<string> log, List<string> errors)
    {
        TypeDefinition td = module.GetType("ch.sycoforge.Decal.EnumHelper");
        if (td == null) { errors.Add(Tag + ": no type ch.sycoforge.Decal.EnumHelper"); return 0; }
        MethodDefinition m = td.Methods.FirstOrDefault(x => x.Name == "GetAllEnums" && x.HasGenericParameters && x.HasBody);
        if (m == null) { errors.Add(Tag + ": no EnumHelper::GetAllEnums<T>()"); return 0; }

        var listGit = m.ReturnType as GenericInstanceType;
        if (listGit == null || listGit.GenericArguments.Count != 1)
        {
            errors.Add(Tag + ": EnumHelper::GetAllEnums<T> unexpected return type");
            return 0;
        }
        GenericParameter tp = m.GenericParameters[0];
        var core = module.TypeSystem.CoreLibrary;

        var typeRef = new TypeReference("System", "Type", module, core);
        var rthRef = new TypeReference("System", "RuntimeTypeHandle", module, core) { IsValueType = true };
        var enumRef = new TypeReference("System", "Enum", module, core);
        var arrayRef = new TypeReference("System", "Array", module, core);

        var getTypeFromHandle = new MethodReference("GetTypeFromHandle", typeRef, typeRef) { HasThis = false };
        getTypeFromHandle.Parameters.Add(new ParameterDefinition(rthRef));

        var enumGetValues = new MethodReference("GetValues", arrayRef, enumRef) { HasThis = false };
        enumGetValues.Parameters.Add(new ParameterDefinition(typeRef));

        var enumToObject = new MethodReference("ToObject", module.TypeSystem.Object, enumRef) { HasThis = false };
        enumToObject.Parameters.Add(new ParameterDefinition(typeRef));
        enumToObject.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var arrayGetLen = new MethodReference("get_Length", module.TypeSystem.Int32, arrayRef) { HasThis = true };

        var listCtor = new MethodReference(".ctor", module.TypeSystem.Void, listGit) { HasThis = true };
        var listOpenTp = listGit.ElementType.GenericParameters.Count > 0
            ? listGit.ElementType.GenericParameters[0]
            : new GenericParameter("T", listGit.ElementType);
        if (listGit.ElementType.GenericParameters.Count == 0)
            listGit.ElementType.GenericParameters.Add(listOpenTp);
        var listAdd = new MethodReference("Add", module.TypeSystem.Void, listGit) { HasThis = true };
        listAdd.Parameters.Add(new ParameterDefinition(listOpenTp));

        // var list = new List<T>();
        // int n = 1 << Enum.GetValues(typeof(T)).Length;
        // for (int i = 1; i < n; i++) list.Add((T)Enum.ToObject(typeof(T), i));
        // return list;
        m.Body = new MethodBody(m) { InitLocals = true };
        var vList = new VariableDefinition(listGit);
        var vType = new VariableDefinition(typeRef);
        var vN = new VariableDefinition(module.TypeSystem.Int32);
        var vI = new VariableDefinition(module.TypeSystem.Int32);
        m.Body.Variables.Add(vList);
        m.Body.Variables.Add(vType);
        m.Body.Variables.Add(vN);
        m.Body.Variables.Add(vI);

        ILProcessor il = m.Body.GetILProcessor();
        Instruction loopBody = il.Create(OpCodes.Ldloc, vList);
        Instruction loopCond = il.Create(OpCodes.Ldloc, vI);

        il.Emit(OpCodes.Newobj, listCtor);
        il.Emit(OpCodes.Stloc, vList);

        il.Emit(OpCodes.Ldtoken, tp);
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Stloc, vType);

        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, vType);
        il.Emit(OpCodes.Call, enumGetValues);
        il.Emit(OpCodes.Callvirt, arrayGetLen);
        il.Emit(OpCodes.Shl);
        il.Emit(OpCodes.Stloc, vN);

        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, vI);
        il.Emit(OpCodes.Br, loopCond);

        il.Append(loopBody);
        il.Emit(OpCodes.Ldloc, vType);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Call, enumToObject);
        il.Emit(OpCodes.Unbox_Any, tp);
        il.Emit(OpCodes.Callvirt, listAdd);

        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);

        il.Append(loopCond);
        il.Emit(OpCodes.Ldloc, vN);
        il.Emit(OpCodes.Blt, loopBody);

        il.Emit(OpCodes.Ldloc, vList);
        il.Emit(OpCodes.Ret);

        changed.Add(m);
        log.Add(Tag + " repaired ch.sycoforge.Decal.EnumHelper::GetAllEnums<T>()");
        return 1;
    }

    static MethodReference FindCall(MethodDefinition m, string fullName)
    {
        foreach (Instruction ins in m.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.FullName == fullName) return mr;
        }
        return null;
    }
}
